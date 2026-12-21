using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.OpenGl;

/// <summary>
/// Cross-platform native OpenGL Core Profile backend implementing <see cref="IShaderPreviewDevice"/>
/// for Linux (EGL 1.5 surfaceless / GLX fallback) and macOS (CGL 4.1 Core).
/// Translates Unity DXBC SM4/SM5 shaders to GLSL via <see cref="DxbcToGlslTranslator"/> and transparently
/// falls back to <see cref="DxbcComputeInterpreter"/> on OpenGL 4.1 contexts without GL compute shaders.
/// </summary>
internal sealed unsafe partial class OpenGlPreviewDevice : IShaderPreviewDevice
{
    private const uint GL_CLAMP_TO_BORDER = 0x812D;
    private const uint GL_TEXTURE_BORDER_COLOR = 0x1004;
    private const uint GL_PIXEL_PACK_BUFFER = 0x88EB;
    private const uint GL_STREAM_READ = 0x88E1;
    private const uint GL_SYNC_GPU_COMMANDS_COMPLETE = 0x9117;
    private const uint GL_SYNC_FLUSH_COMMANDS_BIT = 0x00000001;
    private const uint GL_ALREADY_SIGNALED = 0x911A;
    private const uint GL_TIMEOUT_EXPIRED = 0x911B;
    private const uint GL_CONDITION_SATISFIED = 0x911C;

    private readonly OpenGlOffscreenContext _context;
    private readonly GlDispatchTable _gl;
    private readonly OpenGlContextCapabilities _caps;
    private readonly GlslTargetProfile _profile;

    private readonly uint _drawFbo;
    private readonly uint _readFbo;
    private readonly uint _blitReadFbo;
    private readonly uint _blitDrawFbo;
    private readonly uint _emptyVao;
    private uint _presentPackBuffer;
    private nint _presentFence;
    private int _presentBytes;
    internal bool HasPendingPresentation => _presentFence != 0;

    private readonly delegate* unmanaged<uint, uint, void> _glEnablei;
    private readonly delegate* unmanaged<uint, uint, void> _glDisablei;
    private readonly delegate* unmanaged<uint, byte, byte, byte, byte, void> _glColorMaski;
    private readonly delegate* unmanaged<uint, uint, uint, uint, uint, void> _glBlendFuncSeparatei;
    private readonly delegate* unmanaged<uint, uint, uint, void> _glBlendEquationSeparatei;
    private readonly bool _supportsPerTargetBlend;

    private int _nextHandleId = 1;
    private readonly Dictionary<int, GlBufferResource> _buffers = new();
    private readonly Dictionary<int, GlComputeBufferResource> _computeBuffers = new();
    private readonly Dictionary<int, GlAppendBufferResource> _appendBuffers = new();
    private readonly Dictionary<int, GlTextureResource> _textures = new();
    private readonly Dictionary<int, GlSamplerResource> _samplers = new();
    private readonly Dictionary<int, GlGraphicsPipelineResource> _graphicsPipelines = new();
    private readonly Dictionary<int, GlComputePipelineResource> _computePipelines = new();

    // Active pipeline & binding state
    private GlGraphicsPipelineResource? _activeGraphicsPipeline;
    private GlComputePipelineResource? _activeComputePipeline;
    private GpuAppendBufferHandle _activeAppendTarget;
    private readonly BoundVertexStream[] _boundVertexStreams = new BoundVertexStream[8];
    private int _boundVertexStreamCount;
    private GlBufferResource? _boundIndexBuffer;
    private int _boundIndexByteOffset;
    private PreviewPrimitiveTopology _activeTopology = PreviewPrimitiveTopology.TriangleList;

    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundConstantBuffer> _boundConstantBuffers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuTextureHandle> _boundTextures = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuSamplerHandle> _boundSamplers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundStructuredSource> _boundStructuredBuffers = new();
    private readonly Dictionary<int, GpuComputeBufferHandle> _boundComputeOutputBuffers = new();
    private readonly Dictionary<int, GpuTextureHandle> _boundComputeOutputTextures = new();

    private bool _disposed;

    public string BackendName { get; }

    internal PreviewMemoryMetrics CaptureMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long buffers = 0, textures = 0, managed = 0;
        foreach (var buffer in _buffers.Values)
        {
            buffers += buffer.ByteSize;
            managed += buffer.CpuShadow?.LongLength ?? 0;
            if (!ReferenceEquals(buffer.ConstantReadbackCache, buffer.CpuShadow))
                managed += buffer.ConstantReadbackCache?.LongLength ?? 0;
        }
        foreach (var buffer in _computeBuffers.Values)
            buffers += buffer.ByteSize;
        foreach (var buffer in _appendBuffers.Values)
            buffers += (long)buffer.Capacity * buffer.ElementStride + sizeof(uint);
        foreach (var texture in _textures.Values)
        {
            if (texture.IsLayerView) continue;
            var desc = texture.Desc with { IncludeStencil = false };
            if (!texture.Format.IsCompressed && PreviewTextureFormatInfo.IsBlockCompressed(desc.Format))
                desc = desc with { Format = PreviewTextureFormat.Rgba8Unorm };
            textures += PreviewMemoryMetrics.EstimateTextureBytes(desc);
            if (texture.ShadowDepthMirror != 0)
                textures += (long)desc.Width * desc.Height * sizeof(float);
        }
        return new(buffers, textures, _presentPackBuffer == 0 ? 0 : _presentBytes, 0, managed);
    }
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.OpenGL;
    public PreviewDeviceCapabilities Capabilities { get; }

    internal bool UsesNativeGlCompute => _profile.SupportsComputeShaders;
    internal GlslTargetProfile TargetProfile => _profile;
    internal OpenGlContextCapabilities ContextCapabilities => _caps;

    internal OpenGlPreviewDevice() : this(forceSoftware: null, forceGl41Profile: false)
    {
    }

    internal OpenGlPreviewDevice(bool? forceSoftware, bool forceGl41Profile = false)
        : this(OpenGlOffscreenContext.Create(forceSoftware), forceGl41Profile)
    {
    }

    internal OpenGlPreviewDevice(OpenGlOffscreenContext.Viewport viewport)
        : this(viewport.CreateShared(), forceGl41Profile: false)
    {
        _presentSlots = [new(this, viewport), new(this, viewport)];
        Capabilities = Capabilities with { SupportsZeroCopyPresentation = true };
    }

    private OpenGlPreviewDevice(OpenGlOffscreenContext context, bool forceGl41Profile)
    {
        _context = context;
        _gl = _context.Gl;
        _caps = _context.Capabilities;
        if (!_caps.SupportsGl41)
        {
            _context.Dispose();
            throw new NotSupportedException(
                $"OpenGL 4.1 Core or newer is required for shader preview (host reported OpenGL {_caps.MajorVersion}.{_caps.MinorVersion} on {_caps.Renderer}).");
        }

        bool allowGl43 = !forceGl41Profile && _caps.SupportsGl43;
        _profile = allowGl43
            ? new GlslTargetProfile(
                GlslVersion: 430,
                UseClipControlZeroToOne: _caps.SupportsClipControl,
                SupportsShaderStorageBuffers: _caps.SupportsShaderStorageBuffer,
                SupportsComputeShaders: _caps.SupportsCompute,
                SupportsVertexLayerOutput: _caps.SupportsVertexLayerSelect,
                SupportsTextureQueryLevels: true,
                FlipClipY: true)
            : GlslTargetProfile.OpenGl41Core;

        string profileLabel = allowGl43
            ? $"OpenGL {_caps.MajorVersion}.{_caps.MinorVersion} Core"
            : $"OpenGL {Math.Min(_caps.MajorVersion, 4)}.{Math.Min(_caps.MinorVersion, 1)} Core";
        BackendName = $"{profileLabel} ({_caps.ContextApi})";

        int uboAlignment = 256;
        try
        {
            using (_context.EnterScope())
            {
                _profile = _profile with
                {
                    TextureLimits = new GlslTextureLimits(
                        _gl.GetInteger(GlDispatchTable.GL_MAX_TEXTURE_IMAGE_UNITS),
                        _gl.GetInteger(GlDispatchTable.GL_MAX_VERTEX_TEXTURE_IMAGE_UNITS),
                        _gl.GetInteger(GlDispatchTable.GL_MAX_GEOMETRY_TEXTURE_IMAGE_UNITS),
                        _gl.GetInteger(GlDispatchTable.GL_MAX_TESS_CONTROL_TEXTURE_IMAGE_UNITS),
                        _gl.GetInteger(GlDispatchTable.GL_MAX_TESS_EVALUATION_TEXTURE_IMAGE_UNITS),
                        _gl.GetInteger(GlDispatchTable.GL_MAX_COMBINED_TEXTURE_IMAGE_UNITS),
                        _caps.SupportsBindlessTexture)
                };
                int queriedAlign = _gl.GetInteger(GlDispatchTable.GL_UNIFORM_BUFFER_OFFSET_ALIGNMENT);
                if (queriedAlign > 0)
                {
                    uboAlignment = queriedAlign;
                }
                _gl.Enable(GlDispatchTable.GL_TEXTURE_CUBE_MAP_SEAMLESS);
                if (_profile.UseClipControlZeroToOne && _gl.ClipControl != null)
                {
                    _gl.ClipControl(GlDispatchTable.GL_LOWER_LEFT, GlDispatchTable.GL_ZERO_TO_ONE);
                }

                _drawFbo = _gl.GenFramebuffer();
                _readFbo = _gl.GenFramebuffer();
                _blitReadFbo = _gl.GenFramebuffer();
                _blitDrawFbo = _gl.GenFramebuffer();
                _emptyVao = _gl.GenVertexArray();

                _glEnablei = (delegate* unmanaged<uint, uint, void>)_context.GetProcAddress("glEnablei");
                _glDisablei = (delegate* unmanaged<uint, uint, void>)_context.GetProcAddress("glDisablei");
                _glColorMaski = (delegate* unmanaged<uint, byte, byte, byte, byte, void>)_context.GetProcAddress("glColorMaski");
                _glBlendFuncSeparatei = (delegate* unmanaged<uint, uint, uint, uint, uint, void>)_context.GetProcAddress("glBlendFuncSeparatei");
                _glBlendEquationSeparatei = (delegate* unmanaged<uint, uint, uint, void>)_context.GetProcAddress("glBlendEquationSeparatei");
                _supportsPerTargetBlend = _glEnablei != null && _glDisablei != null && _glColorMaski != null &&
                    _glBlendFuncSeparatei != null && _glBlendEquationSeparatei != null;

                _gl.DrainErrors();
            }
        }
        catch
        {
            Dispose();
            throw;
        }

        Capabilities = new PreviewDeviceCapabilities(
            SupportsCompute: true, // Native GL 4.3+ compute OR pure-C# DxbcComputeInterpreter fallback on GL 4.1
            SupportsAppendBuffer: _profile.SupportsShaderStorageBuffers &&
                _caps.SupportsImageLoadStore &&
                _caps.MaxFragmentShaderStorageBlocks >= 2,
            SupportsVertexRenderTargetArrayIndex: true, // Native ARB_shader_viewport_layer_array OR synthesized pass-through GS
            SupportsClipControlZeroToOne: _profile.UseClipControlZeroToOne,
            SupportsS3tc: _caps.SupportsS3tc,
            SupportsRgtc: _caps.SupportsRgtc,
            SupportsBptc: _caps.SupportsBptc,
            MaxMsaaSamples: _caps.MaxMsaaSamples,
            IsSoftwareRenderer: _caps.IsSoftwareRenderer,
            SupportsNativeSpirV: false,
            SupportsNativeDxil: false,
            SupportsSeparateSamplers: false,
            MaxColorAttachments: 8,
            SupportsConstantBufferRange: true,
            ConstantBufferOffsetAlignment: uboAlignment,
            SupportsMapNoOverwriteCb: true,
            SupportsInstancedDrawing: true,
            SupportsIndex16: true,
            SupportsIndexBufferOffset: true);
    }

    public IDisposable EnterContextScope() => _context.EnterScope();

    private readonly PresentSlot[]? _presentSlots;
    private int _nextPresentSlot;
    internal bool SharesViewport => _presentSlots != null;

    internal PresentSlot AcquirePresentation(int width, int height)
    {
        if (_presentSlots == null)
            throw new InvalidOperationException("The OpenGL device has no shared viewport.");

        for (int i = 0; i < _presentSlots.Length; i++)
        {
            var slot = _presentSlots[_nextPresentSlot];
            _nextPresentSlot ^= 1;
            if (slot.TryAcquire(width, height)) return slot;
        }
        throw new OpenGlPresentBusyException();
    }

    internal sealed class OpenGlPresentBusyException()
        : InvalidOperationException("The viewport still owns both OpenGL presentation textures.");

    // Only the worker allocates or deletes textures. Each packet retains the slot
    // until the viewport replaces the frame or discards it before drawing.
    internal sealed class PresentSlot(OpenGlPreviewDevice device, OpenGlOffscreenContext.Viewport viewport)
    {
        private readonly object _sync = new();
        private long _generation;
        private bool _published;
        private nint _ready, _consumed;
        private uint _texture;
        private bool _disposed;
        internal GpuTextureHandle Target { get; private set; }

        internal bool TryAcquire(int width, int height)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed || !viewport.IsActive, this);
                if (_published) return false;
                var gl = device._gl;
                if (_consumed != 0)
                {
                    gl.WaitSync(_consumed, 0, ulong.MaxValue);
                    gl.DeleteSync(_consumed);
                    _consumed = 0;
                }
                if (_ready != 0)
                {
                    gl.DeleteSync(_ready); // The frame was dropped before the first draw.
                    _ready = 0;
                }
                if (Target.IsValid)
                {
                    var desc = device.GetTexture(Target).Desc;
                    if (desc.Width == width && desc.Height == height) return true;
                    device.DestroyTexture(Target);
                    Target = default;
                }
                Target = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _texture = device.GetTexture(Target).GlTexture;
                return true;
            }
        }

        internal PresentPacket Publish()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed || !viewport.IsActive, this);
                if (!Target.IsValid || _published)
                    throw new InvalidOperationException("OpenGL presentation texture is not writable.");
                _ready = Fence(device._gl);
                _published = true;
                return new PresentPacket(this, ++_generation);
            }
        }

        private static nint Fence(GlSyncCommands gl)
        {
            nint fence = gl.FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            if (fence == 0) throw new InvalidOperationException("OpenGL could not create a presentation fence.");
            gl.Flush();
            return fence;
        }

        internal bool Draw(long generation, OpenGlOffscreenContext.Viewport? current, Action<int> draw)
        {
            lock (_sync)
            {
                if (!_published || _generation != generation || !ReferenceEquals(current, viewport) || !viewport.IsActive)
                    return false;
                var gl = viewport.Gl;
                if (_ready != 0)
                {
                    gl.WaitSync(_ready, 0, ulong.MaxValue);
                    gl.DeleteSync(_ready);
                    _ready = 0;
                }
                try
                {
                    draw(unchecked((int)_texture));
                }
                finally
                {
                    // A repaint supersedes the previous fence in this same command stream.
                    if (_consumed != 0) gl.DeleteSync(_consumed);
                    _consumed = 0;
                    try { _consumed = Fence(gl); }
                    catch { _published = false; _disposed = true; throw; }
                }
                return true;
            }
        }

        internal void Release(long generation)
        {
            lock (_sync)
                if (_generation == generation) _published = false;
        }

        internal void Close()
        {
            lock (_sync)
            {
                _disposed = true;
                _published = false;
                if (_ready != 0) device._gl.DeleteSync(_ready);
                if (_consumed != 0) device._gl.DeleteSync(_consumed);
                _ready = _consumed = 0;
            }
        }
    }

    internal readonly record struct PresentPacket(PresentSlot Slot, long Generation)
    {
        internal bool Draw(OpenGlOffscreenContext.Viewport? current, Action<int> draw) =>
            Slot.Draw(Generation, current, draw);
        internal void Release() => Slot.Release(Generation);
    }

    // -------------------------------------------------------------------------
    // Buffers
    // -------------------------------------------------------------------------

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        ActiveProfiler?.RecordUpload(initialData.Length);
        uint target = MapBufferTarget(kind);
        uint usage = mutable ? GlDispatchTable.GL_DYNAMIC_DRAW : GlDispatchTable.GL_STATIC_DRAW;
        int byteSize = initialData.Length;
        if (byteSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialData), "Buffer byte length must be positive.");
        }

        uint glBuffer = _gl.GenBuffer();
        _gl.BindBuffer(target, glBuffer);
        fixed (byte* ptr = initialData)
        {
            _gl.BufferData(target, byteSize, ptr, usage);
        }
        _gl.BindBuffer(target, 0);
        _gl.CheckError("CreateBuffer");

        uint tboTexture = 0;
        if (kind == PreviewBufferKind.StructuredShaderResource && !_profile.SupportsShaderStorageBuffers)
        {
            tboTexture = CreateBufferTexture(glBuffer);
        }

        byte[]? cpuShadow = (kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource) && !_profile.SupportsComputeShaders
            ? initialData.ToArray()
            : null;

        int id = _nextHandleId++;
        _buffers.Add(id, new GlBufferResource(glBuffer, tboTexture, kind, byteSize, structureStride, mutable, cpuShadow));
        return new GpuBufferHandle(id);
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        ActiveProfiler?.RecordUpload(data.Length);
        var resource = GetBuffer(buffer);
        uint target = MapBufferTarget(resource.Kind);
        _gl.BindBuffer(target, resource.GlBuffer);
        if (data.Length <= resource.ByteSize)
        {
            if (!data.IsEmpty)
            {
                fixed (byte* ptr = data)
                {
                    _gl.BufferSubData(target, 0, data.Length, ptr);
                }
            }
            if (resource.Kind == PreviewBufferKind.Constant && data.Length < resource.ByteSize)
            {
                int tailLen = resource.ByteSize - data.Length;
                byte[] zeros = new byte[tailLen];
                fixed (byte* zeroPtr = zeros)
                {
                    _gl.BufferSubData(target, data.Length, tailLen, zeroPtr);
                }
            }
        }
        else
        {
            fixed (byte* ptr = data)
            {
                _gl.BufferData(target, data.Length, ptr, resource.Mutable ? GlDispatchTable.GL_DYNAMIC_DRAW : GlDispatchTable.GL_STATIC_DRAW);
            }
            resource.ByteSize = data.Length;
        }
        _gl.BindBuffer(target, 0);
        resource.ConstantReadbackCache = null;

        if (resource.CpuShadow != null || (!_profile.SupportsComputeShaders && resource.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource))
        {
            if (resource.CpuShadow == null || resource.CpuShadow.Length < resource.ByteSize)
            {
                var shadow = new byte[resource.ByteSize];
                data.CopyTo(shadow);
                resource.CpuShadow = shadow;
            }
            else
            {
                data.CopyTo(resource.CpuShadow);
                if (resource.Kind == PreviewBufferKind.Constant && data.Length < resource.CpuShadow.Length)
                {
                    resource.CpuShadow.AsSpan(data.Length).Clear();
                }
            }
        }
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var resource = GetBuffer(buffer);
        uint target = MapBufferTarget(resource.Kind);
        void* mapped;
        _gl.BindBuffer(target, resource.GlBuffer);
        try
        {
            if (!noOverwrite)
            {
                // Queued draws can finish reading the previous store when the ring wraps.
                _gl.BufferData(target, resource.ByteSize, null, GlDispatchTable.GL_DYNAMIC_DRAW);
                _gl.CheckError("MapDynamicBuffer orphan");
            }
            const uint flags = GlDispatchTable.GL_MAP_WRITE_BIT | GlDispatchTable.GL_MAP_UNSYNCHRONIZED_BIT;
            mapped = _gl.MapBufferRange(target, 0, resource.ByteSize, flags);
        }
        finally
        {
            _gl.BindBuffer(target, 0);
        }
        if (mapped == null)
        {
            throw new InvalidOperationException("OpenGL glMapBufferRange returned a null pointer.");
        }
        // A mapped write bypasses UpdateBuffer. Only CPU readers need a fresh copy.
        resource.CpuShadow = null;
        resource.ConstantReadbackCache = null;
        return (nint)mapped;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        var resource = GetBuffer(buffer);
        uint target = MapBufferTarget(resource.Kind);
        _gl.BindBuffer(target, resource.GlBuffer);
        var valid = _gl.UnmapBuffer(target);
        _gl.BindBuffer(target, 0);
        if (valid == 0)
            throw new InvalidOperationException("OpenGL reported invalid buffer data after unmapping.");
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        if (elementCount <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(elementCount), "Compute buffer count and stride must be positive.");
        }

        int byteSize = checked(elementCount * elementStride);
        var zeros = new byte[byteSize];
        uint glBuffer = _gl.GenBuffer();
        uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
        _gl.BindBuffer(target, glBuffer);
        fixed (byte* ptr = zeros)
        {
            _gl.BufferData(target, byteSize, ptr, GlDispatchTable.GL_DYNAMIC_COPY);
        }
        _gl.BindBuffer(target, 0);
        _gl.CheckError("CreateComputeBuffer");

        uint tboTexture = !_profile.SupportsShaderStorageBuffers ? CreateBufferTexture(glBuffer) : 0;
        int id = _nextHandleId++;
        _computeBuffers.Add(id, new GlComputeBufferResource(glBuffer, tboTexture, elementCount, elementStride, byteSize));
        return new GpuComputeBufferHandle(id);
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        if (!Capabilities.SupportsAppendBuffer)
        {
            throw new NotSupportedException("This OpenGL context does not support fragment shader append structured buffers (requires OpenGL 4.3+ SSBO/image support).");
        }
        if (capacity <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Append buffer capacity and stride must be positive.");
        }

        int byteSize = checked(capacity * elementStride);
        uint dataBuffer = _gl.GenBuffer();
        _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, dataBuffer);
        _gl.BufferData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, byteSize, null, GlDispatchTable.GL_DYNAMIC_COPY);

        uint zero = 0;
        uint counterBuffer = _gl.GenBuffer();
        _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, counterBuffer);
        _gl.BufferData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, sizeof(uint), &zero, GlDispatchTable.GL_DYNAMIC_COPY);
        _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, 0);
        _gl.CheckError("CreateAppendBuffer");

        int id = _nextHandleId++;
        _appendBuffers.Add(id, new GlAppendBufferResource(dataBuffer, counterBuffer, capacity, elementStride));
        return new GpuAppendBufferHandle(id);
    }

    private uint CreateBufferTexture(uint glBuffer)
    {
        uint tex = _gl.GenTexture();
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, tex);
        _gl.TexBuffer(GlDispatchTable.GL_TEXTURE_BUFFER, GlDispatchTable.GL_R32UI, glBuffer);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, 0);
        _gl.CheckError("CreateBufferTexture");
        return tex;
    }

    // -------------------------------------------------------------------------
    // Textures
    // -------------------------------------------------------------------------

    internal bool CanUploadLayerArray(ShaderPreviewTexture map)
    {
        if (!_caps.SupportsTextureArrays) return false;
        ResolveTextureFormat(map.Format, map.Srgb, out bool needsCpuDecode);
        return !needsCpuDecode;
    }

    internal GpuTextureHandle UploadLayerArray(IReadOnlyList<ShaderPreviewTexture> layers)
    {
        var first = layers[0];
        var desc = new PreviewTextureDesc(first.Width, first.Height, first.Format,
            PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
            ShaderPreviewTextureDimension.Texture2DArray, first.MipCount, layers.Count, Srgb: first.Srgb);
        var fmt = ResolveTextureFormat(desc.Format, desc.Srgb, out bool needsCpuDecode);
        var storage = (delegate* unmanaged<uint, int, uint, int, int, int, void>)_context.GetProcAddress("glTexStorage3D");
        if (!_caps.SupportsTextureArrays || needsCpuDecode || storage == null)
            throw new NotSupportedException("Terrain texture arrays require native immutable storage.");

        const uint target = GlDispatchTable.GL_TEXTURE_2D_ARRAY;
        uint texture = _gl.GenTexture();
        try
        {
            _gl.BindTexture(target, texture);
            _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);
            storage(target, desc.MipLevels, fmt.InternalFormat, desc.Width, desc.Height, layers.Count);
            int offset = 0;
            for (int mip = 0; mip < desc.MipLevels; mip++)
            {
                int width = Math.Max(1, desc.Width >> mip);
                int height = Math.Max(1, desc.Height >> mip);
                int bytes = fmt.IsCompressed ? CompressedSliceBytes(desc.Format, width, height)
                    : checked(width * height * PreviewTextureFormatInfo.GetBytesPerBlock(desc.Format));
                for (int layer = 0; layer < layers.Count; layer++)
                {
                    var data = layers[layer].Pixels.AsSpan(offset, bytes);
                    Upload2DArraySlice(target, mip, layer, width, height, desc.Format, fmt, false, data);
                    ActiveProfiler?.RecordUpload(bytes);
                }
                offset = checked(offset + bytes);
            }
            foreach (var layer in layers)
                if (layer.Pixels.Length != offset)
                    throw new InvalidDataException("Incorrect mip layout in the terrain texture array.");
            _gl.CheckError("UploadLayerArray");
            int id = _nextHandleId++;
            _textures.Add(id, new GlTextureResource(texture, target, desc, fmt));
            return new GpuTextureHandle(id);
        }
        catch
        {
            _gl.DeleteTexture(texture);
            throw;
        }
        finally
        {
            _gl.BindTexture(target, 0);
        }
    }

    internal GpuTextureHandle CreateLayerView(GpuTextureHandle array, int layer)
    {
        var source = GetTexture(array);
        var view = (delegate* unmanaged<uint, uint, uint, uint, uint, uint, uint, uint, void>)_context.GetProcAddress("glTextureView");
        if (view == null) throw new NotSupportedException("OpenGL texture views are unavailable.");
        uint texture = _gl.GenTexture();
        try
        {
            view(texture, GlDispatchTable.GL_TEXTURE_2D, source.GlTexture, source.Format.InternalFormat,
                0, (uint)source.Desc.MipLevels, (uint)layer, 1);
            _gl.CheckError("CreateLayerView");
            int id = _nextHandleId++;
            var desc = source.Desc with { Dimension = ShaderPreviewTextureDimension.Texture2D, ArraySize = 1 };
            _textures.Add(id, new GlTextureResource(texture, GlDispatchTable.GL_TEXTURE_2D, desc, source.Format) { IsLayerView = true });
            return new GpuTextureHandle(id);
        }
        catch
        {
            _gl.DeleteTexture(texture);
            throw;
        }
    }

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        ActiveProfiler?.RecordUpload(initialData.Length);
        if (desc.Width <= 0 || desc.Height <= 0 || desc.MipLevels <= 0 || desc.ArraySize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(desc), "Invalid texture dimensions.");
        }
        if (desc.Dimension == ShaderPreviewTextureDimension.TextureCubeArray && (desc.ArraySize < 6 || desc.ArraySize % 6 != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(desc),
                $"TextureCubeArray requires ArraySize >= 6 and divisible by 6 (got {desc.ArraySize}).");
        }

        GlTextureFormatInfo fmt = ResolveTextureFormat(desc.Format, desc.Srgb, out bool needsCpuDecode);
        uint target = ResolveTextureTarget(desc);
        bool generateMips = desc.GenerateMips
            && target == GlDispatchTable.GL_TEXTURE_2D
            && !fmt.IsCompressed
            && !PreviewTextureFormatInfo.IsDepthFormat(desc.Format)
            && desc.SampleCount <= 1
            && desc.MipLevels <= 1
            && (desc.Width > 1 || desc.Height > 1);
        int effectiveMipLevels = generateMips
            ? PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height)
            : desc.MipLevels;
        PreviewTextureDesc effectiveDesc = generateMips
            ? desc with { MipLevels = effectiveMipLevels }
            : desc;

        uint glTex = _gl.GenTexture();
        _gl.BindTexture(target, glTex);
        _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);

        try
        {
            if (target == GlDispatchTable.GL_TEXTURE_2D_MULTISAMPLE)
            {
                _gl.TexImage2DMultisample(target, desc.SampleCount, fmt.InternalFormat, desc.Width, desc.Height, 1);
            }
            else
            {
                _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_BASE_LEVEL, 0);
                _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MAX_LEVEL, Math.Max(0, effectiveMipLevels - 1));
                _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_NEAREST);
                _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_NEAREST);
                _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                if (target is GlDispatchTable.GL_TEXTURE_3D or GlDispatchTable.GL_TEXTURE_CUBE_MAP or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
                {
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_R, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                }

                if (desc.Format == PreviewTextureFormat.A8Unorm)
                {
                    int* swizzle = stackalloc int[]
                    {
                        (int)GlDispatchTable.GL_ZERO, (int)GlDispatchTable.GL_ZERO,
                        (int)GlDispatchTable.GL_ZERO, (int)GlDispatchTable.GL_RED
                    };
                    _gl.TexParameteriv(target, GlDispatchTable.GL_TEXTURE_SWIZZLE_RGBA, swizzle);
                }

                UploadTextureData(desc, target, fmt, needsCpuDecode, initialData, subresources);
                if (generateMips && !initialData.IsEmpty)
                {
                    _gl.GenerateMipmap(GlDispatchTable.GL_TEXTURE_2D);
                }
            }

            _gl.BindTexture(target, 0);
            _gl.CheckError($"CreateTexture({desc.Format}, {desc.Dimension}, {desc.Width}x{desc.Height})");
        }
        catch
        {
            _gl.BindTexture(target, 0);
            _gl.DeleteTexture(glTex);
            throw;
        }

        int id = _nextHandleId++;
        _textures.Add(id, new GlTextureResource(glTex, target, effectiveDesc, fmt));
        return new GpuTextureHandle(id);
    }

    private void UploadTextureData(PreviewTextureDesc desc, uint target, GlTextureFormatInfo fmt, bool needsCpuDecode,
        ReadOnlySpan<byte> initialData, ReadOnlySpan<PreviewTextureSubresource> subresources)
    {
        bool hasData = !initialData.IsEmpty;
        int mips = desc.MipLevels;
        int slices = desc.ArraySize;

        if (target == GlDispatchTable.GL_TEXTURE_2D)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                ReadOnlySpan<byte> sliceData = hasData ? GetSubresourceSlice(initialData, subresources, mip) : default;
                Upload2DLevel(GlDispatchTable.GL_TEXTURE_2D, mip, w, h, desc.Format, fmt, needsCpuDecode, sliceData);
            }
        }
        else if (target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
        {
            for (int face = 0; face < 6; face++)
            {
                uint faceTarget = GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + (uint)face;
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    int subIndex = face * mips + mip;
                    ReadOnlySpan<byte> sliceData = hasData ? GetSubresourceSlice(initialData, subresources, subIndex) : default;
                    Upload2DLevel(faceTarget, mip, w, h, desc.Format, fmt, needsCpuDecode, sliceData);
                }
            }
        }
        else if (target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                if (fmt.IsCompressed && !needsCpuDecode)
                {
                    int sliceSize = CompressedSliceBytes(desc.Format, w, h);
                    _gl.CompressedTexImage3D(target, mip, fmt.InternalFormat, w, h, slices, 0,
                        checked(sliceSize * slices), null);
                }
                else
                {
                    _gl.TexImage3D(target, mip, (int)fmt.InternalFormat, w, h, slices, 0,
                        fmt.PixelFormat, fmt.PixelType, null);
                }

                if (hasData)
                {
                    for (int slice = 0; slice < slices; slice++)
                    {
                        int subIndex = slice * mips + mip;
                        ReadOnlySpan<byte> sliceData = GetSubresourceSlice(initialData, subresources, subIndex);
                        Upload2DArraySlice(target, mip, slice, w, h, desc.Format, fmt, needsCpuDecode, sliceData);
                    }
                }
            }
        }
        else if (target == GlDispatchTable.GL_TEXTURE_3D)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                int d = Math.Max(1, desc.Depth >> mip);
                ReadOnlySpan<byte> mipData = hasData ? GetSubresourceSlice(initialData, subresources, mip) : default;
                if (fmt.IsCompressed && !needsCpuDecode)
                {
                    int size = hasData ? mipData.Length : checked(CompressedSliceBytes(desc.Format, w, h) * d);
                    fixed (byte* ptr = mipData)
                    {
                        _gl.CompressedTexImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, fmt.InternalFormat, w, h, d, 0, size,
                            hasData ? ptr : null);
                    }
                }
                else if (needsCpuDecode && hasData)
                {
                    int sliceBytes = CompressedSliceBytes(desc.Format, w, h);
                    var decoded = new byte[checked(w * h * d * 4)];
                    for (int z = 0; z < d; z++)
                    {
                        DecodeCompressedBlockSlice(desc.Format, mipData.Slice(z * sliceBytes, sliceBytes), w, h,
                            decoded.AsSpan(z * w * h * 4, w * h * 4));
                    }
                    fixed (byte* ptr = decoded)
                    {
                        _gl.TexImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, (int)fmt.InternalFormat, w, h, d, 0,
                            fmt.PixelFormat, fmt.PixelType, ptr);
                    }
                }
                else
                {
                    fixed (byte* ptr = mipData)
                    {
                        _gl.TexImage3D(GlDispatchTable.GL_TEXTURE_3D, mip, (int)fmt.InternalFormat, w, h, d, 0,
                            fmt.PixelFormat, fmt.PixelType, hasData ? ptr : null);
                    }
                }
            }
        }
    }

    private void Upload2DLevel(uint faceOr2DTarget, int mip, int w, int h, PreviewTextureFormat format,
        GlTextureFormatInfo fmt, bool needsCpuDecode, ReadOnlySpan<byte> data)
    {
        if (fmt.IsCompressed && !needsCpuDecode)
        {
            int size = data.IsEmpty ? CompressedSliceBytes(format, w, h) : data.Length;
            fixed (byte* ptr = data)
            {
                _gl.CompressedTexImage2D(faceOr2DTarget, mip, fmt.InternalFormat, w, h, 0, size, data.IsEmpty ? null : ptr);
            }
        }
        else if (needsCpuDecode && !data.IsEmpty)
        {
            var decoded = new byte[checked(w * h * 4)];
            DecodeCompressedBlockSlice(format, data, w, h, decoded);
            fixed (byte* ptr = decoded)
            {
                _gl.TexImage2D(faceOr2DTarget, mip, (int)fmt.InternalFormat, w, h, 0, fmt.PixelFormat, fmt.PixelType, ptr);
            }
        }
        else
        {
            fixed (byte* ptr = data)
            {
                _gl.TexImage2D(faceOr2DTarget, mip, (int)fmt.InternalFormat, w, h, 0, fmt.PixelFormat, fmt.PixelType,
                    data.IsEmpty ? null : ptr);
            }
        }
    }

    private void Upload2DArraySlice(uint target, int mip, int slice, int w, int h, PreviewTextureFormat format,
        GlTextureFormatInfo fmt, bool needsCpuDecode, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }
        if (fmt.IsCompressed && !needsCpuDecode)
        {
            fixed (byte* ptr = data)
            {
                _gl.CompressedTexSubImage3D(target, mip, 0, 0, slice, w, h, 1,
                    fmt.InternalFormat, data.Length, ptr);
            }
        }
        else if (needsCpuDecode)
        {
            var decoded = new byte[checked(w * h * 4)];
            DecodeCompressedBlockSlice(format, data, w, h, decoded);
            fixed (byte* ptr = decoded)
            {
                _gl.TexSubImage3D(target, mip, 0, 0, slice, w, h, 1,
                    fmt.PixelFormat, fmt.PixelType, ptr);
            }
        }
        else
        {
            fixed (byte* ptr = data)
            {
                _gl.TexSubImage3D(target, mip, 0, 0, slice, w, h, 1,
                    fmt.PixelFormat, fmt.PixelType, ptr);
            }
        }
    }

    private static ReadOnlySpan<byte> GetSubresourceSlice(ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources, int index)
    {
        if (subresources.IsEmpty)
        {
            return index == 0 ? initialData : default;
        }
        if ((uint)index >= (uint)subresources.Length)
        {
            throw new InvalidDataException($"Missing subresource descriptor at index {index}.");
        }
        var sub = subresources[index];
        return initialData.Slice(sub.Offset, sub.Length);
    }

    private static int CompressedSliceBytes(PreviewTextureFormat format, int w, int h)
    {
        int cols = (w + 3) / 4;
        int rows = (h + 3) / 4;
        return checked(cols * rows * PreviewTextureFormatInfo.GetBytesPerBlock(format));
    }

    private static void DecodeCompressedBlockSlice(PreviewTextureFormat format, ReadOnlySpan<byte> compressed,
        int width, int height, Span<byte> bgraOut)
    {
        bool ok = format switch
        {
            PreviewTextureFormat.Bc1Unorm => TextureDecoder.DecodeDXT1(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc2Unorm => TextureDecoder.DecodeDXT3(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc3Unorm => TextureDecoder.DecodeDXT5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc4Unorm => TextureDecoder.DecodeBC4(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc5Unorm => TextureDecoder.DecodeBC5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc6hUf16 => TextureDecoder.DecodeBC6(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc7Unorm => TextureDecoder.DecodeBC7(compressed, width, height, bgraOut),
            _ => throw new NotSupportedException($"CPU fallback decode is not implemented for {format}.")
        };
        if (!ok)
        {
            throw new InvalidDataException($"Texture2DDecoder failed to decode {format} ({width}x{height}).");
        }
    }

    public void GenerateTextureMips(GpuTextureHandle texture)
    {
        var tex = GetTexture(texture);
        if (!tex.Desc.GenerateMips || tex.Desc.MipLevels <= 1 || tex.Target != GlDispatchTable.GL_TEXTURE_2D ||
            (tex.Desc.Usage & PreviewTextureUsage.RenderTarget) == 0)
            throw new InvalidOperationException("The OpenGL render target has no mip chain.");
        _gl.BindTexture(tex.Target, tex.GlTexture);
        _gl.GenerateMipmap(tex.Target);
        _gl.BindTexture(tex.Target, 0);
        _gl.CheckError("GenerateTextureMips");
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        ActiveProfiler?.RecordUpload(pixels.Length);
        var tex = GetTexture(texture);
        int w = Math.Max(1, tex.Desc.Width >> mipLevel);
        int h = Math.Max(1, tex.Desc.Height >> mipLevel);
        int bpp = PreviewTextureFormatInfo.GetBytesPerBlock(tex.Desc.Format);
        int expectedPitch = checked(w * bpp);

        _gl.BindTexture(tex.Target, tex.GlTexture);
        _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);
        int unpackRowLength = rowPitch > expectedPitch && (rowPitch % bpp == 0) ? rowPitch / bpp : 0;
        if (unpackRowLength > 0)
        {
            _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ROW_LENGTH, unpackRowLength);
        }

        try
        {
            fixed (byte* ptr = pixels)
            {
                if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
                {
                    _gl.TexSubImage3D(tex.Target, mipLevel, 0, 0, arraySlice, w, h, 1,
                        tex.Format.PixelFormat, tex.Format.PixelType, ptr);
                }
                else if (tex.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
                {
                    _gl.TexSubImage2D(GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + (uint)arraySlice, mipLevel,
                        0, 0, w, h, tex.Format.PixelFormat, tex.Format.PixelType, ptr);
                }
                else
                {
                    _gl.TexSubImage2D(GlDispatchTable.GL_TEXTURE_2D, mipLevel, 0, 0, w, h,
                        tex.Format.PixelFormat, tex.Format.PixelType, ptr);
                    if (mipLevel == 0 && tex.Desc.GenerateMips && !tex.Format.IsCompressed && tex.Desc.MipLevels > 1)
                    {
                        _gl.GenerateMipmap(GlDispatchTable.GL_TEXTURE_2D);
                    }
                }
            }
        }
        finally
        {
            if (unpackRowLength > 0)
            {
                _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ROW_LENGTH, 0);
            }
            _gl.BindTexture(tex.Target, 0);
            tex.ShadowDepthMirrorDirty = true;
        }
    }

    // -------------------------------------------------------------------------
    // Samplers
    // -------------------------------------------------------------------------

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        uint MapWrap(int wrapMode) => desc.BorderZero
            ? GL_CLAMP_TO_BORDER
            : wrapMode switch
            {
                0 => GlDispatchTable.GL_REPEAT,
                1 => GlDispatchTable.GL_CLAMP_TO_EDGE,
                2 => GlDispatchTable.GL_MIRRORED_REPEAT,
                3 => _caps.SupportsMirrorClampToEdge ? GlDispatchTable.GL_MIRROR_CLAMP_TO_EDGE : GlDispatchTable.GL_CLAMP_TO_EDGE,
                _ => throw new InvalidDataException($"Invalid sampler wrap mode {wrapMode}.")
            };

        uint wrapU = MapWrap(desc.EffectiveWrapU);
        uint wrapV = MapWrap(desc.EffectiveWrapV);
        uint wrapW = MapWrap(desc.EffectiveWrapW);

        bool useAniso = desc.FilterMode > 0 && desc.Anisotropy > 1;
        uint minFilter;
        uint magFilter;
        if (useAniso)
        {
            magFilter = GlDispatchTable.GL_LINEAR;
            minFilter = GlDispatchTable.GL_LINEAR_MIPMAP_LINEAR;
        }
        else
        {
            (magFilter, minFilter) = desc.FilterMode switch
            {
                0 => (GlDispatchTable.GL_NEAREST, GlDispatchTable.GL_NEAREST_MIPMAP_NEAREST),
                1 => (GlDispatchTable.GL_LINEAR, GlDispatchTable.GL_LINEAR_MIPMAP_NEAREST),
                2 => (GlDispatchTable.GL_LINEAR, GlDispatchTable.GL_LINEAR_MIPMAP_LINEAR),
                _ => throw new InvalidDataException($"Invalid sampler filter mode {desc.FilterMode}.")
            };
        }

        uint sampler = _gl.GenSampler();
        _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)wrapU);
        _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)wrapV);
        _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_WRAP_R, (int)wrapW);
        if (desc.BorderZero)
        {
            float* border = stackalloc float[] { 0f, 0f, 0f, 0f };
            _gl.SamplerParameterfv(sampler, GL_TEXTURE_BORDER_COLOR, border);
        }
        _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)magFilter);
        _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)minFilter);
        _gl.SamplerParameterf(sampler, GlDispatchTable.GL_TEXTURE_LOD_BIAS, desc.MipBias);
        if (useAniso && _caps.SupportsAnisotropy)
        {
            _gl.SamplerParameterf(sampler, GlDispatchTable.GL_TEXTURE_MAX_ANISOTROPY,
                Math.Clamp(desc.Anisotropy, 1f, _caps.MaxAnisotropy));
        }
        if (desc.Comparison)
        {
            _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_COMPARE_MODE, (int)GlDispatchTable.GL_COMPARE_REF_TO_TEXTURE);
            _gl.SamplerParameteri(sampler, GlDispatchTable.GL_TEXTURE_COMPARE_FUNC, (int)MapDepthFunc(desc.ComparisonFunc));
        }
        _gl.CheckError("CreateSampler");

        int id = _nextHandleId++;
        _samplers.Add(id, new GlSamplerResource(sampler, desc));
        return new GpuSamplerHandle(id);
    }

    // -------------------------------------------------------------------------
    // Pipelines
    // -------------------------------------------------------------------------

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (desc.IsBokehCollect && !Capabilities.SupportsAppendBuffer)
        {
            throw new NotSupportedException("Bokeh point collection requires OpenGL 4.3+ shader storage buffer support.");
        }
        if ((desc.Hull != null || desc.Domain != null) && !_caps.SupportsTessellation)
        {
            throw new NotSupportedException("This OpenGL context does not support tessellation shaders (OpenGL 4.0+ required).");
        }

        var request = new DxbcGraphicsTranslationRequest(
            VertexBytecode: desc.Vertex.Bytecode,
            FragmentBytecode: desc.Fragment?.Bytecode,
            Profile: _profile,
            GeometryBytecode: desc.Geometry?.Bytecode,
            HullBytecode: desc.Hull?.Bytecode,
            DomainBytecode: desc.Domain?.Bytecode,
            ForceLayerArrayOutput: desc.OutputArraySize > 1,
            HasAppendBuffer: desc.IsBokehCollect,
            SharedFragmentTextures: desc.Fragment?.SharedTextures);

        TranslatedGraphicsProgram translated = DxbcToGlslTranslator.TranslateGraphics(request);
        var compiledShaders = new List<uint>(5);
        uint program = 0;
        uint vao = 0;

        try
        {
            compiledShaders.Add(_gl.CompileShaderStage(GlDispatchTable.GL_VERTEX_SHADER, translated.Vertex.GlslSource));
            if (translated.TessControl != null)
            {
                compiledShaders.Add(_gl.CompileShaderStage(GlDispatchTable.GL_TESS_CONTROL_SHADER, translated.TessControl.GlslSource));
            }
            if (translated.TessEvaluation != null)
            {
                compiledShaders.Add(_gl.CompileShaderStage(GlDispatchTable.GL_TESS_EVALUATION_SHADER, translated.TessEvaluation.GlslSource));
            }
            if (translated.Geometry != null)
            {
                compiledShaders.Add(_gl.CompileShaderStage(GlDispatchTable.GL_GEOMETRY_SHADER, translated.Geometry.GlslSource));
            }
            if (translated.Fragment != null)
            {
                compiledShaders.Add(_gl.CompileShaderStage(GlDispatchTable.GL_FRAGMENT_SHADER, translated.Fragment.GlslSource));
            }
            else
            {
                // Attach a minimal empty fragment shader for depth-only passes to guarantee Core Profile link compatibility (including macOS 4.1).
                string emptyFs = $"#version {_profile.GlslVersion} core\nvoid main() {{}}\n";
                compiledShaders.Add(_gl.CompileShaderStage(GlDispatchTable.GL_FRAGMENT_SHADER, emptyFs));
            }

            program = _gl.LinkProgramStages(CollectionsMarshal.AsSpan(compiledShaders));
            var bindless = ConfigureProgramBindings(program, translated.UniformBuffers, translated.CombinedSamplers, translated.StorageBuffers);

            var resolvedAttrs = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
            var attributeBindings = BuildVertexAttributeBindings(translated.VertexInputs, resolvedAttrs);
            vao = _gl.GenVertexArray();
            _gl.CheckError("CreateGraphicsPipeline");

            int id = _nextHandleId++;
            _graphicsPipelines.Add(id, new GlGraphicsPipelineResource(program, vao, desc, translated, attributeBindings, bindless));
            return new GpuGraphicsPipelineHandle(id);
        }
        catch
        {
            if (vao != 0) _gl.DeleteVertexArray(vao);
            if (program != 0) _gl.DeleteProgram(program);
            throw;
        }
        finally
        {
            foreach (uint shader in compiledShaders)
            {
                _gl.DeleteShader(shader);
            }
        }
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        DxbcProgram parsed = DxbcParser.Parse(desc.Kernel.Stage.Bytecode);
        int id = _nextHandleId++;
        _computePipelines.Add(id, new GlComputePipelineResource(desc, parsed));
        return new GpuComputePipelineHandle(id);
    }

    private BindlessUniform[]? ConfigureProgramBindings(
        uint program,
        IReadOnlyList<GlslUniformBufferBinding> uniformBuffers,
        IReadOnlyList<GlslCombinedSamplerBinding> combinedSamplers,
        IReadOnlyList<GlslStorageBufferBinding> storageBuffers)
    {
        foreach (var ub in uniformBuffers)
        {
            uint blockIndex = _gl.GetUniformBlockIndexUtf8(program, ub.GlslBlockName);
            if (blockIndex != GlDispatchTable.GL_INVALID_INDEX)
            {
                _gl.UniformBlockBinding(program, blockIndex, (uint)ub.BindingPoint);
            }
        }

        _gl.UseProgram(program);
        List<BindlessUniform>? bindless = null;
        foreach (var sampler in combinedSamplers)
        {
            int loc = _gl.GetUniformLocationUtf8(program, sampler.GlslUniformName);
            if (loc < 0) continue;
            if (sampler.IsBindless)
                (bindless ??= []).Add(new BindlessUniform(sampler, loc));
            else
                _gl.Uniform1i(loc, sampler.TextureUnit);
        }
        foreach (var sb in storageBuffers)
        {
            if (sb.UsesTextureBuffer)
            {
                int loc = _gl.GetUniformLocationUtf8(program, sb.GlslName);
                if (loc >= 0)
                {
                    _gl.Uniform1i(loc, sb.TextureUnit);
                }
            }
        }
        _gl.UseProgram(0);
        return bindless?.ToArray();
    }

    private static VertexAttributeSlot[] BuildVertexAttributeBindings(
        IReadOnlyList<GlslVertexInputBinding> glslInputs,
        IReadOnlyList<PreviewVertexAttribute> descAttrs)
    {
        var list = new List<VertexAttributeSlot>(glslInputs.Count);
        foreach (var input in glslInputs)
        {
            PreviewVertexAttribute? match = null;
            for (int i = 0; i < descAttrs.Count; i++)
            {
                var candidate = descAttrs[i];
                if (candidate.SemanticIndex == input.SemanticIndex &&
                    candidate.SemanticName.Equals(input.SemanticName, StringComparison.OrdinalIgnoreCase))
                {
                    match = candidate;
                    break;
                }
            }
            if (match is { } attr)
            {
                if (attr.ComponentCount is < 1 or > 4)
                {
                    throw new ArgumentOutOfRangeException(nameof(descAttrs),
                        $"Vertex attribute '{attr.SemanticName}{attr.SemanticIndex}' has invalid component count {attr.ComponentCount} (must be 1..4).");
                }
                if (attr.ByteOffset < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(descAttrs),
                        $"Vertex attribute '{attr.SemanticName}{attr.SemanticIndex}' has negative byte offset {attr.ByteOffset}.");
                }
                list.Add(new VertexAttributeSlot(input.Location, attr.ComponentCount, attr.ByteOffset, attr.InputSlot, attr.Format, input.ComponentType));
            }
        }
        return list.ToArray();
    }

    // -------------------------------------------------------------------------
    // Clears & Bindings
    // -------------------------------------------------------------------------

    public void ClearBindings()
    {
        _boundConstantBuffers.Clear();
        _boundTextures.Clear();
        _boundSamplers.Clear();
        _boundStructuredBuffers.Clear();
        _boundComputeOutputBuffers.Clear();
        _boundComputeOutputTextures.Clear();
        _activeAppendTarget = default;
        Array.Clear(_boundVertexStreams);
        _boundVertexStreamCount = 0;
        _boundIndexBuffer = null;
        _boundIndexByteOffset = 0;
        _gl.UseProgram(0);
    }

    public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size,
        bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f)
    {
        if (colorTarget.IsValid)
        {
            ClearColor(colorTarget, new NumericsVector4(background, background, background, 1f));
        }
        if (depthTarget.IsValid)
        {
            ClearDepth(depthTarget, depthValue, clearStencil: true);
        }
        if (showBackgroundPattern && colorTarget.IsValid)
        {
            ClearBackgroundTiles(colorTarget, size);
        }
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) =>
        ClearColor(colorTarget, color, arraySlice: -1, mipLevel: 0);

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0)
    {
        var tex = GetTexture(colorTarget);
        ResetWriteMasksForClear();
        if (tex.Desc.Srgb)
        {
            _gl.Enable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
        }
        else
        {
            _gl.Disable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
        }
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _drawFbo);
        ClearDrawFboAttachments();
        AttachColorToDrawFbo(GlDispatchTable.GL_COLOR_ATTACHMENT0, tex, arraySlice, mipLevel);
        uint attachment = GlDispatchTable.GL_COLOR_ATTACHMENT0;
        _gl.DrawBuffers(1, &attachment);

        float* clear = stackalloc float[] { color.X, color.Y, color.Z, color.W };
        _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, clear);
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        tex.ShadowDepthMirrorDirty = true;
    }

    public void Flush()
    {
        if (!_disposed)
        {
            _gl.Flush();
        }
    }

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        var tex = GetTexture(depthTarget);
        ResetWriteMasksForClear();
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _drawFbo);
        ClearDrawFboAttachments();
        AttachDepthToDrawFbo(tex);
        _gl.DrawBuffer(GlDispatchTable.GL_NONE);

        if (clearStencil && tex.Desc.Format == PreviewTextureFormat.Depth24Stencil8)
        {
            _gl.ClearBufferfi(GlDispatchTable.GL_DEPTH_STENCIL, 0, value, 0);
        }
        else
        {
            _gl.ClearBufferfv(GlDispatchTable.GL_DEPTH, 0, &value);
        }
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
    }

    private void ClearBackgroundTiles(GpuTextureHandle colorTarget, int size)
    {
        var tex = GetTexture(colorTarget);
        ResetWriteMasksForClear();
        if (tex.Desc.Srgb)
        {
            _gl.Enable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
        }
        else
        {
            _gl.Disable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
        }
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _drawFbo);
        ClearDrawFboAttachments();
        AttachColorToDrawFbo(GlDispatchTable.GL_COLOR_ATTACHMENT0, tex);
        uint attachment = GlDispatchTable.GL_COLOR_ATTACHMENT0;
        _gl.DrawBuffers(1, &attachment);

        _gl.Enable(GlDispatchTable.GL_SCISSOR_TEST);
        float* tileColor = stackalloc float[] { 0.32f, 0.35f, 0.40f, 1f };
        const int tiles = 8;
        for (int row = 0; row < tiles; row++)
        {
            int top = row * size / tiles;
            int bottom = (row + 1) * size / tiles;
            for (int col = row % 2; col < tiles; col += 2)
            {
                int left = col * size / tiles;
                int right = (col + 1) * size / tiles;
                _gl.Scissor(left, top, right - left, bottom - top);
                _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, tileColor);
            }
        }
        _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST);
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
    }

    public void ClearComputeOutput(GpuComputeBufferHandle buffer)
    {
        var resource = GetComputeBuffer(buffer);
        var zeros = new byte[resource.ByteSize];
        uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
        _gl.BindBuffer(target, resource.GlBuffer);
        fixed (byte* ptr = zeros)
        {
            _gl.BufferSubData(target, 0, resource.ByteSize, ptr);
        }
        _gl.BindBuffer(target, 0);
    }

    public void ClearComputeOutput(GpuTextureHandle texture)
    {
        var tex = GetTexture(texture);
        tex.ShadowDepthMirrorDirty = true;
        if (_profile.GlslVersion >= 430 && _caps.SupportsClearTexture && _gl.ClearTexImage != null)
        {
            uint* zeros = stackalloc uint[] { 0, 0, 0, 0 };
            for (int mip = 0; mip < tex.Desc.MipLevels; mip++)
            {
                _gl.ClearTexImage(tex.GlTexture, mip, tex.Format.PixelFormat, tex.Format.PixelType, zeros);
            }
            return;
        }

        // GL 4.1 fallback: clear every mip and layer/slice/face via FBO
        ResetWriteMasksForClear();
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _drawFbo);
        ClearDrawFboAttachments();
        float* zeroColor = stackalloc float[] { 0f, 0f, 0f, 0f };
        uint attachment = GlDispatchTable.GL_COLOR_ATTACHMENT0;
        _gl.DrawBuffers(1, &attachment);
        for (int mip = 0; mip < tex.Desc.MipLevels; mip++)
        {
            if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
            {
                for (int slice = 0; slice < tex.Desc.ArraySize; slice++)
                {
                    _gl.FramebufferTextureLayer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
                        tex.GlTexture, mip, slice);
                    _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, zeroColor);
                }
            }
            else if (tex.Target == GlDispatchTable.GL_TEXTURE_3D)
            {
                int mipDepth = Math.Max(1, tex.Desc.Depth >> mip);
                for (int z = 0; z < mipDepth; z++)
                {
                    _gl.FramebufferTextureLayer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
                        tex.GlTexture, mip, z);
                    _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, zeroColor);
                }
            }
            else if (tex.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
            {
                for (uint face = 0; face < 6; face++)
                {
                    _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
                        GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + face, tex.GlTexture, mip);
                    _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, zeroColor);
                }
            }
            else
            {
                _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
                    tex.Target, tex.GlTexture, mip);
                _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, zeroColor);
            }
        }
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
    }

    private void ResetWriteMasksForClear()
    {
        _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST);
        _gl.ColorMask(1, 1, 1, 1);
        _gl.DepthMask(1);
        _gl.StencilMaskSeparate(GlDispatchTable.GL_FRONT_AND_BACK, 0xFF);
    }

    // -------------------------------------------------------------------------
    // Render Pass, Pipeline State & Resource Binding
    // -------------------------------------------------------------------------

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        var pipeline = GetGraphicsPipeline(pass.Pipeline);
        _activeGraphicsPipeline = pipeline;
        _activeComputePipeline = null;
        _activeAppendTarget = pass.AppendTarget;

        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _drawFbo);
        ClearDrawFboAttachments();

        Span<GpuTextureHandle> colorTargets = stackalloc GpuTextureHandle[8];
        int drawBufCount = pass.CopyColorTargets(colorTargets);
        uint* drawBufs = stackalloc uint[8];
        bool hasSrgbColorTarget = false;
        for (int i = 0; i < drawBufCount; i++)
        {
            var colorTex = GetTexture(colorTargets[i]);
            uint attachment = GlDispatchTable.GL_COLOR_ATTACHMENT0 + (uint)i;
            int arraySlice = i == 0 ? pass.RenderTargetArraySlice : -1;
            int mipSlice = i == 0 ? pass.RenderTargetMipSlice : 0;
            AttachColorToDrawFbo(attachment, colorTex, arraySlice, mipSlice);
            colorTex.ShadowDepthMirrorDirty = true;
            hasSrgbColorTarget |= colorTex.Desc.Srgb;
            drawBufs[i] = attachment;
        }
        if (hasSrgbColorTarget)
        {
            _gl.Enable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
        }
        else
        {
            _gl.Disable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
        }
        if (drawBufCount > 0)
        {
            _gl.DrawBuffers(drawBufCount, drawBufs);
        }
        else
        {
            _gl.DrawBuffer(GlDispatchTable.GL_NONE);
        }

        if (pass.DepthTarget.IsValid)
        {
            AttachDepthToDrawFbo(GetTexture(pass.DepthTarget));
        }

        uint status = _gl.CheckFramebufferStatus(GlDispatchTable.GL_DRAW_FRAMEBUFFER);
        if (status != GlDispatchTable.GL_FRAMEBUFFER_COMPLETE)
        {
            throw new InvalidOperationException($"OpenGL render pass FBO is incomplete (0x{status:X4}).");
        }

        _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST);
        _gl.Viewport(pass.ViewportX, pass.ViewportY, pass.ViewportWidth, pass.ViewportHeight);
        ApplyGraphicsState(pipeline.Desc.State, pipeline.Desc.ColorTargetBlends,
            pipeline.Desc.Multisampled || pipeline.Desc.DepthBlitSamples > 1, pass.StencilReference,
            pipeline.Desc.FrontCounterClockwise);

        if (pass.AppendTarget.IsValid)
        {
            var append = GetAppendBuffer(pass.AppendTarget);
            uint zero = 0;
            _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, append.CounterBuffer);
            _gl.BufferSubData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, 0, sizeof(uint), &zero);
            _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, 0);
        }

        _gl.UseProgram(pipeline.Program);
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
        SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset: 0);

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        _boundVertexStreams[0] = new BoundVertexStream(GetBuffer(vertexBuffer), vertexStride, 0);
        _boundVertexStreamCount = 1;
        _boundIndexBuffer = GetBuffer(indexBuffer);
        _boundIndexByteOffset = indexByteOffset;
        _activeTopology = topology;
    }

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer) =>
        SetVertexStreams(streams, indexBuffer, indexByteOffset: 0);

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        if (streams.Length > _boundVertexStreams.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(streams),
                $"OpenGL preview supports at most {_boundVertexStreams.Length} simultaneous vertex streams.");
        }
        for (int i = 0; i < streams.Length; i++)
        {
            var s = streams[i];
            _boundVertexStreams[i] = new BoundVertexStream(s.Buffer.IsValid ? GetBuffer(s.Buffer) : null, s.Stride, s.Offset);
        }
        _boundVertexStreamCount = streams.Length;
        if (indexBuffer.IsValid)
        {
            _boundIndexBuffer = GetBuffer(indexBuffer);
            _boundIndexByteOffset = indexByteOffset;
        }
    }

    public void SetTopology(PreviewPrimitiveTopology topology) => _activeTopology = topology;

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        _activeComputePipeline = GetComputePipeline(pipeline);
        _activeGraphicsPipeline = null;
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        _boundConstantBuffers[(stage, slot)] = new BoundConstantBuffer(buffer, 0, 0);

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset < 0 || byteSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Constant buffer range offset and size must be non-negative.");
        }
        _boundConstantBuffers[(stage, slot)] = new BoundConstantBuffer(buffer, byteOffset, byteSize);
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) =>
        _boundTextures[(stage, slot)] = texture;

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) =>
        _boundSamplers[(stage, slot)] = sampler;

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromBuffer(buffer);

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) =>
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromComputeBuffer(buffer);

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) =>
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromAppendBuffer(buffer);

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) =>
        _boundComputeOutputBuffers[slot] = buffer;

    public void SetComputeOutput(int slot, GpuTextureHandle texture) =>
        _boundComputeOutputTextures[slot] = texture;

    // -------------------------------------------------------------------------
    // Drawing & Compute Dispatch
    // -------------------------------------------------------------------------

    public void DrawIndexed(int indexCount, int startIndex = 0)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexed.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexed.");
        }

        ApplyGraphicsBindings(pipeline);
        BindPipelineVao(pipeline, _boundIndexBuffer);
        PrepareTopology(_activeTopology, pipeline.Translated.TessellationControlPoints);

        bool is16Bit = _boundIndexBuffer.Kind == PreviewBufferKind.Index16;
        uint indexType = is16Bit ? GlDispatchTable.GL_UNSIGNED_SHORT : GlDispatchTable.GL_UNSIGNED_INT;
        int indexStride = is16Bit ? sizeof(ushort) : sizeof(uint);
        nuint indexByteOffset = checked((nuint)(_boundIndexByteOffset + startIndex * indexStride));
        _gl.DrawElements(MapTopology(_activeTopology), indexCount, indexType, (void*)indexByteOffset);
        _gl.BindVertexArray(0);
        if (_activeAppendTarget.IsValid && _gl.MemoryBarrier != null)
        {
            _gl.MemoryBarrier(GlDispatchTable.GL_SHADER_STORAGE_BARRIER_BIT | GlDispatchTable.GL_ATOMIC_COUNTER_BARRIER_BIT);
        }
    }

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (indexCount <= 0 || instanceCount <= 0)
        {
            return;
        }
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexedInstanced.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexedInstanced.");
        }

        ApplyGraphicsBindings(pipeline);
        BindPipelineVao(pipeline, _boundIndexBuffer);
        PrepareTopology(_activeTopology, pipeline.Translated.TessellationControlPoints);

        uint mode = MapTopology(_activeTopology);
        bool is16Bit = _boundIndexBuffer.Kind == PreviewBufferKind.Index16;
        uint indexType = is16Bit ? GlDispatchTable.GL_UNSIGNED_SHORT : GlDispatchTable.GL_UNSIGNED_INT;
        int indexStride = is16Bit ? sizeof(ushort) : sizeof(uint);
        void* indexByteOffset = (void*)checked((nuint)(_boundIndexByteOffset + startIndex * indexStride));
        if (startInstance != 0 && _gl.DrawElementsInstancedBaseVertexBaseInstance != null)
        {
            _gl.DrawElementsInstancedBaseVertexBaseInstance(mode, indexCount, indexType,
                indexByteOffset, instanceCount, baseVertex, checked((uint)startInstance));
        }
        else if (baseVertex != 0)
        {
            _gl.DrawElementsInstancedBaseVertex(mode, indexCount, indexType,
                indexByteOffset, instanceCount, baseVertex);
        }
        else
        {
            _gl.DrawElementsInstanced(mode, indexCount, indexType,
                indexByteOffset, instanceCount);
        }
        _gl.BindVertexArray(0);
        if (_activeAppendTarget.IsValid && _gl.MemoryBarrier != null)
        {
            _gl.MemoryBarrier(GlDispatchTable.GL_SHADER_STORAGE_BARRIER_BIT | GlDispatchTable.GL_ATOMIC_COUNTER_BARRIER_BIT);
        }
    }

    public void DrawVertices(int vertexCount)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawVertices.");
        ApplyGraphicsBindings(pipeline);
        BindPipelineVao(pipeline, indexBuffer: null);
        PrepareTopology(_activeTopology, pipeline.Translated.TessellationControlPoints);
        _gl.DrawArrays(MapTopology(_activeTopology), 0, vertexCount);
        _gl.BindVertexArray(0);
    }

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawAppendPoints.");
        var append = GetAppendBuffer(appendBuffer);

        if (_gl.MemoryBarrier != null)
        {
            _gl.MemoryBarrier(GlDispatchTable.GL_SHADER_STORAGE_BARRIER_BIT |
                GlDispatchTable.GL_ATOMIC_COUNTER_BARRIER_BIT |
                GlDispatchTable.GL_BUFFER_UPDATE_BARRIER_BIT);
        }

        uint count = 0;
        _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, append.CounterBuffer);
        _gl.GetBufferSubData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, 0, sizeof(uint), &count);
        _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, 0);

        int drawCount = (int)Math.Min(count, (uint)append.Capacity);
        if (drawCount <= 0)
        {
            return;
        }

        ApplyGraphicsBindings(pipeline);
        _gl.BindVertexArray(_emptyVao);
        _gl.DrawArrays(GlDispatchTable.GL_POINTS, 0, drawCount);
        _gl.BindVertexArray(0);
    }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ)
    {
        var pipeline = _activeComputePipeline ?? throw new InvalidOperationException("No active compute pipeline for Dispatch.");

        if (_profile.SupportsComputeShaders && _gl.DispatchCompute != null && _gl.BindImageTexture != null)
        {
            DispatchNativeGlCompute(pipeline, groupsX, groupsY, groupsZ);
        }
        else
        {
            DispatchCpuComputeFallback(pipeline, groupsX, groupsY, groupsZ);
        }
    }

    private void DispatchNativeGlCompute(GlComputePipelineResource pipeline, uint groupsX, uint groupsY, uint groupsZ)
    {
        // Compile/retrieve variant matching the currently bound UAV image formats
        var uavFormats = new Dictionary<int, DxbcImageFormat>();
        var keyParts = new List<string>(_boundComputeOutputTextures.Count);
        foreach (var (slot, texHandle) in _boundComputeOutputTextures)
        {
            var tex = GetTexture(texHandle);
            var imgFmt = MapToDxbcImageFormat(tex.Desc.Format);
            uavFormats[slot] = imgFmt;
            keyParts.Add($"{slot}:{(int)imgFmt}");
        }
        keyParts.Sort(StringComparer.Ordinal);
        string variantKey = string.Join(",", keyParts);

        if (!pipeline.CompiledVariants.TryGetValue(variantKey, out var variant))
        {
            var translated = DxbcToGlslTranslator.TranslateCompute(
                new DxbcComputeTranslationRequest(pipeline.Desc.Kernel.Stage.Bytecode, _profile, uavFormats));
            uint shader = _gl.CompileShaderStage(GlDispatchTable.GL_COMPUTE_SHADER, translated.Compute.GlslSource);
            uint program = 0;
            try
            {
                Span<uint> stages = stackalloc uint[] { shader };
                program = _gl.LinkProgramStages(stages);
                ConfigureProgramBindings(program, translated.UniformBuffers, translated.CombinedSamplers, translated.StorageBuffers);
            }
            catch
            {
                if (program != 0) _gl.DeleteProgram(program);
                throw;
            }
            finally
            {
                _gl.DeleteShader(shader);
            }

            variant = new GlCompiledComputeVariant(program, translated);
            pipeline.CompiledVariants.Add(variantKey, variant);
        }

        _gl.UseProgram(variant.Program);
        BindUniformBuffers(variant.Translated.UniformBuffers);
        BindCombinedSamplers(variant.Translated.CombinedSamplers);
        BindStorageBuffers(variant.Translated.StorageBuffers);

        foreach (var img in variant.Translated.Images)
        {
            if (!_boundComputeOutputTextures.TryGetValue(img.DxbcUavSlot, out var texHandle))
            {
                throw new InvalidDataException($"No writable texture bound at compute UAV slot u{img.DxbcUavSlot}.");
            }
            var tex = GetTexture(texHandle);
            tex.ShadowDepthMirrorDirty = true;
            byte layered = tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY
                or GlDispatchTable.GL_TEXTURE_3D
                or GlDispatchTable.GL_TEXTURE_CUBE_MAP
                or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY
                ? (byte)1
                : (byte)0;
            uint access = img.IsReadWrite ? GlDispatchTable.GL_READ_WRITE : GlDispatchTable.GL_WRITE_ONLY;
            _gl.BindImageTexture((uint)img.ImageUnit, tex.GlTexture, 0, layered, 0, access, MapImageInternalFormat(img.Format));
        }

        _gl.DispatchCompute(groupsX, groupsY, groupsZ);
        if (_gl.MemoryBarrier != null)
        {
            _gl.MemoryBarrier(GlDispatchTable.GL_ALL_BARRIER_BITS);
        }
        _gl.UseProgram(0);
        _gl.CheckError("DispatchNativeGlCompute");
    }

    private void DispatchCpuComputeFallback(GlComputePipelineResource pipeline, uint groupsX, uint groupsY, uint groupsZ)
    {
        var cbs = new Dictionary<int, byte[]>();
        foreach (var ((stage, slot), bound) in _boundConstantBuffers)
        {
            if (stage == ShaderPreviewProgramKind.Compute)
            {
                var buf = GetBuffer(bound.Handle);
                byte[] full = ReadBufferBytes(buf);
                if (bound.ByteOffset > 0 || bound.ByteSize > 0)
                {
                    int len = bound.ByteSize > 0
                        ? Math.Min(bound.ByteSize, Math.Max(0, full.Length - bound.ByteOffset))
                        : Math.Max(0, full.Length - bound.ByteOffset);
                    cbs[slot] = full.AsSpan(bound.ByteOffset, len).ToArray();
                }
                else
                {
                    cbs[slot] = full;
                }
            }
        }

        var inTextures = new Dictionary<int, DxbcComputeTextureData>();
        foreach (var ((stage, slot), handle) in _boundTextures)
        {
            if (stage == ShaderPreviewProgramKind.Compute)
            {
                inTextures[slot] = ReadTextureForCompute(GetTexture(handle));
            }
        }

        var samplers = new Dictionary<int, DxbcComputeSamplerState>();
        foreach (var ((stage, slot), handle) in _boundSamplers)
        {
            if (stage == ShaderPreviewProgramKind.Compute)
            {
                var s = GetSampler(handle);
                samplers[slot] = new DxbcComputeSamplerState(s.Desc.FilterMode, s.Desc.WrapMode);
            }
        }

        var inBuffers = new Dictionary<int, DxbcComputeBufferData>();
        foreach (var ((stage, slot), source) in _boundStructuredBuffers)
        {
            if (stage == ShaderPreviewProgramKind.Compute)
            {
                inBuffers[slot] = ReadStructuredSourceForCompute(source);
            }
        }

        var outBuffers = new Dictionary<int, DxbcComputeBufferData>();
        foreach (var (slot, handle) in _boundComputeOutputBuffers)
        {
            var buf = GetComputeBuffer(handle);
            outBuffers[slot] = new DxbcComputeBufferData(buf.ElementCount, buf.ElementStride, ReadGlBufferBytes(buf.GlBuffer, buf.ByteSize));
        }

        var outTextures = new Dictionary<int, DxbcComputeTextureData>();
        foreach (var (slot, handle) in _boundComputeOutputTextures)
        {
            outTextures[slot] = ReadTextureForCompute(GetTexture(handle));
        }

        var bindings = new DxbcComputeResourceBindings
        {
            ConstantBuffers = cbs,
            InputTextures = inTextures,
            Samplers = samplers,
            InputBuffers = inBuffers,
            OutputBuffers = outBuffers,
            OutputTextures = outTextures
        };

        DxbcComputeInterpreter.Execute(pipeline.ParsedProgram, groupsX, groupsY, groupsZ, bindings);

        // Upload modified outputs back to GL
        foreach (var (slot, handle) in _boundComputeOutputBuffers)
        {
            var buf = GetComputeBuffer(handle);
            byte[] updated = outBuffers[slot].Data;
            uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
            _gl.BindBuffer(target, buf.GlBuffer);
            fixed (byte* ptr = updated)
            {
                _gl.BufferSubData(target, 0, Math.Min(buf.ByteSize, updated.Length), ptr);
            }
            _gl.BindBuffer(target, 0);
        }

        foreach (var (slot, handle) in _boundComputeOutputTextures)
        {
            var tex = GetTexture(handle);
            byte[] updated = outTextures[slot].Pixels;
            _gl.BindTexture(tex.Target, tex.GlTexture);
            _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);
            fixed (byte* ptr = updated)
            {
                if (tex.Target == GlDispatchTable.GL_TEXTURE_2D_ARRAY)
                {
                    _gl.TexSubImage3D(GlDispatchTable.GL_TEXTURE_2D_ARRAY, 0, 0, 0, 0,
                        tex.Desc.Width, tex.Desc.Height, tex.Desc.ArraySize,
                        tex.Format.PixelFormat, tex.Format.PixelType, ptr);
                }
                else
                {
                    _gl.TexSubImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, 0, 0,
                        tex.Desc.Width, tex.Desc.Height,
                        tex.Format.PixelFormat, tex.Format.PixelType, ptr);
                }
            }
            _gl.BindTexture(tex.Target, 0);
            tex.ShadowDepthMirrorDirty = true;
        }
    }

    private byte[] ReadBufferBytes(GlBufferResource buffer)
    {
        if (buffer.CpuShadow != null)
        {
            return buffer.CpuShadow;
        }
        return ReadGlBufferBytes(buffer.GlBuffer, buffer.ByteSize);
    }

    private byte[] ReadGlBufferBytes(uint glBuffer, int byteSize)
    {
        var data = new byte[byteSize];
        _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, glBuffer);
        fixed (byte* ptr = data)
        {
            _gl.GetBufferSubData(GlDispatchTable.GL_COPY_READ_BUFFER, 0, byteSize, ptr);
        }
        _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, 0);
        return data;
    }

    private DxbcComputeBufferData ReadStructuredSourceForCompute(BoundStructuredSource source)
    {
        if (source.ComputeBuffer.IsValid)
        {
            var cb = GetComputeBuffer(source.ComputeBuffer);
            return new DxbcComputeBufferData(cb.ElementCount, cb.ElementStride, ReadGlBufferBytes(cb.GlBuffer, cb.ByteSize));
        }
        if (source.Buffer.IsValid)
        {
            var b = GetBuffer(source.Buffer);
            int stride = Math.Max(4, b.StructureStride);
            return new DxbcComputeBufferData(b.ByteSize / stride, stride, ReadBufferBytes(b));
        }
        var ab = GetAppendBuffer(source.AppendBuffer);
        return new DxbcComputeBufferData(ab.Capacity, ab.ElementStride, ReadGlBufferBytes(ab.DataBuffer, ab.Capacity * ab.ElementStride));
    }

    private DxbcComputeTextureData ReadTextureForCompute(GlTextureResource tex)
    {
        var imgFmt = MapToDxbcImageFormat(tex.Desc.Format);
        int bpp = PreviewTextureFormatInfo.GetBytesPerBlock(tex.Desc.Format);
        int byteCount = checked(tex.Desc.Width * tex.Desc.Height * Math.Max(1, tex.Desc.ArraySize) * bpp);
        var pixels = new byte[byteCount];
        _gl.BindTexture(tex.Target, tex.GlTexture);
        _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
        fixed (byte* ptr = pixels)
        {
            _gl.GetTexImage(tex.Target, 0, tex.Format.PixelFormat, tex.Format.PixelType, ptr);
        }
        _gl.BindTexture(tex.Target, 0);
        return new DxbcComputeTextureData(tex.Desc.Width, tex.Desc.Height, tex.Desc.ArraySize, imgFmt, pixels);
    }

    private void ApplyGraphicsBindings(GlGraphicsPipelineResource pipeline)
    {
        BindUniformBuffers(pipeline.Translated.UniformBuffers);
        BindCombinedSamplers(pipeline.Translated.CombinedSamplers);
        if (pipeline.Bindless != null) BindTextureHandles(pipeline.Bindless);
        BindStorageBuffers(pipeline.Translated.StorageBuffers);
    }

    private void BindUniformBuffers(IReadOnlyList<GlslUniformBufferBinding> bindings)
    {
        foreach (var ub in bindings)
        {
            var stage = MapFromDxbcStage(ub.Stage);
            if (_boundConstantBuffers.TryGetValue((stage, ub.DxbcSlot), out var bound))
            {
                var buf = GetBuffer(bound.Handle);
                if (bound.ByteOffset > 0 || bound.ByteSize > 0)
                {
                    int size = bound.ByteSize > 0
                        ? Math.Min(bound.ByteSize, Math.Max(1, buf.ByteSize - bound.ByteOffset))
                        : Math.Max(1, buf.ByteSize - bound.ByteOffset);
                    _gl.BindBufferRange(GlDispatchTable.GL_UNIFORM_BUFFER, (uint)ub.BindingPoint, buf.GlBuffer, bound.ByteOffset, size);
                }
                else
                {
                    _gl.BindBufferBase(GlDispatchTable.GL_UNIFORM_BUFFER, (uint)ub.BindingPoint, buf.GlBuffer);
                }
            }
        }
    }

    private void BindCombinedSamplers(IReadOnlyList<GlslCombinedSamplerBinding> bindings)
    {
        foreach (var cs in bindings)
        {
            if (cs.IsBindless) continue;
            var stage = MapFromDxbcStage(cs.Stage);
            _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0 + (uint)cs.TextureUnit);
            if (_boundTextures.TryGetValue((stage, cs.TextureSlot), out var texHandle))
            {
                var tex = GetTexture(texHandle);
                if (cs.IsShadowComparison && tex.Desc.Format == PreviewTextureFormat.R32Float && tex.Target == GlDispatchTable.GL_TEXTURE_2D)
                {
                    uint shadowTex = EnsureShadowDepthMirror(tex);
                    _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, shadowTex);
                }
                else
                {
                    _gl.BindTexture(tex.Target, tex.GlTexture);
                }
            }
            if (cs.SamplerSlot >= 0 && _boundSamplers.TryGetValue((stage, cs.SamplerSlot), out var samplerHandle))
            {
                var sampler = GetSampler(samplerHandle);
                _gl.BindSampler((uint)cs.TextureUnit, sampler.GlSampler);
            }
            else
            {
                _gl.BindSampler((uint)cs.TextureUnit, 0);
            }
        }
    }

    private void BindStorageBuffers(IReadOnlyList<GlslStorageBufferBinding> bindings)
    {
        foreach (var sb in bindings)
        {
            var stage = MapFromDxbcStage(sb.Stage);
            if (sb.IsAppendBuffer && _activeAppendTarget.IsValid)
            {
                var append = GetAppendBuffer(_activeAppendTarget);
                _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.BindingPoint, append.DataBuffer);
                if (sb.CounterBindingPoint >= 0)
                {
                    _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.CounterBindingPoint, append.CounterBuffer);
                }
                continue;
            }

            if (sb.IsUnorderedAccess && stage == ShaderPreviewProgramKind.Compute)
            {
                if (_boundComputeOutputBuffers.TryGetValue(sb.DxbcSlot, out var uavHandle))
                {
                    var buf = GetComputeBuffer(uavHandle);
                    _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.BindingPoint, buf.GlBuffer);
                }
                continue;
            }

            if (_boundStructuredBuffers.TryGetValue((stage, sb.DxbcSlot), out var src))
            {
                ResolveStructuredGlIds(src, out uint glBuf, out uint tboTex);
                if (sb.UsesTextureBuffer)
                {
                    if (tboTex == 0)
                    {
                        tboTex = EnsureTboForSource(src);
                    }
                    _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0 + (uint)sb.TextureUnit);
                    _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, tboTex);
                    _gl.BindSampler((uint)sb.TextureUnit, 0);
                }
                else
                {
                    _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.BindingPoint, glBuf);
                }
            }
        }
    }

    private void ResolveStructuredGlIds(BoundStructuredSource src, out uint glBuffer, out uint tboTexture)
    {
        if (src.Buffer.IsValid)
        {
            var b = GetBuffer(src.Buffer);
            glBuffer = b.GlBuffer;
            tboTexture = b.TboTexture;
            return;
        }
        if (src.ComputeBuffer.IsValid)
        {
            var cb = GetComputeBuffer(src.ComputeBuffer);
            glBuffer = cb.GlBuffer;
            tboTexture = cb.TboTexture;
            return;
        }
        var ab = GetAppendBuffer(src.AppendBuffer);
        glBuffer = ab.DataBuffer;
        tboTexture = 0;
    }

    private uint EnsureTboForSource(BoundStructuredSource src)
    {
        if (src.Buffer.IsValid)
        {
            var b = GetBuffer(src.Buffer);
            if (b.TboTexture == 0) b.TboTexture = CreateBufferTexture(b.GlBuffer);
            return b.TboTexture;
        }
        if (src.ComputeBuffer.IsValid)
        {
            var cb = GetComputeBuffer(src.ComputeBuffer);
            if (cb.TboTexture == 0) cb.TboTexture = CreateBufferTexture(cb.GlBuffer);
            return cb.TboTexture;
        }
        throw new NotSupportedException("Append buffers cannot be bound as GL 4.1 texture buffers.");
    }

    private void BindPipelineVao(GlGraphicsPipelineResource pipeline, GlBufferResource? indexBuffer)
    {
        _gl.BindVertexArray(pipeline.Vao);
        if (indexBuffer != null)
        {
            _gl.BindBuffer(GlDispatchTable.GL_ELEMENT_ARRAY_BUFFER, indexBuffer.GlBuffer);
        }

        uint lastArrayBuffer = 0;
        foreach (var attr in pipeline.VertexAttributes)
        {
            if ((uint)attr.InputSlot >= (uint)_boundVertexStreamCount ||
                _boundVertexStreams[attr.InputSlot] is not { Buffer: not null } stream)
            {
                throw new InvalidOperationException($"No vertex buffer is bound to input slot {attr.InputSlot}.");
            }

            if (stream.Stride == 0)
            {
                BindConstantVertexAttribute(attr, stream.Buffer, stream.Offset + attr.ByteOffset);
                continue;
            }

            if (stream.Buffer.GlBuffer != lastArrayBuffer)
            {
                _gl.BindBuffer(GlDispatchTable.GL_ARRAY_BUFFER, stream.Buffer.GlBuffer);
                lastArrayBuffer = stream.Buffer.GlBuffer;
            }
            _gl.EnableVertexAttribArray((uint)attr.Location);
            _gl.VertexAttribDivisor((uint)attr.Location, 0);
            void* offsetPtr = (void*)(nuint)(stream.Offset + attr.ByteOffset);
            if (attr.Format == PreviewVertexAttributeFormat.Unorm8)
            {
                _gl.VertexAttribPointer((uint)attr.Location, 4, GlDispatchTable.GL_UNSIGNED_BYTE, 1,
                    stream.Stride, offsetPtr);
            }
            else if (attr.Format == PreviewVertexAttributeFormat.UInt32 ||
                     attr.ComponentType is DxbcComponentType.SInt32 or DxbcComponentType.UInt32)
            {
                _gl.VertexAttribIPointer((uint)attr.Location, attr.ComponentCount,
                    attr.ComponentType == DxbcComponentType.SInt32 ? GlDispatchTable.GL_INT : GlDispatchTable.GL_UNSIGNED_INT,
                    stream.Stride, offsetPtr);
            }
            else
            {
                _gl.VertexAttribPointer((uint)attr.Location, attr.ComponentCount, GlDispatchTable.GL_FLOAT, 0,
                    stream.Stride, offsetPtr);
            }
        }
    }

    private void BindConstantVertexAttribute(VertexAttributeSlot attr, GlBufferResource buffer, int byteOffset)
    {
        _gl.DisableVertexAttribArray((uint)attr.Location);
        byte[] bytes = buffer.ConstantReadbackCache ??= ReadBufferBytes(buffer);
        if (attr.Format == PreviewVertexAttributeFormat.UInt32 ||
            attr.ComponentType is DxbcComponentType.SInt32 or DxbcComponentType.UInt32)
        {
            uint* vals = stackalloc uint[4];
            for (int c = 0; c < 4; c++)
            {
                int pos = byteOffset + c * 4;
                vals[c] = pos >= 0 && pos + 4 <= bytes.Length
                    ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos, 4))
                    : 0u;
            }
            _gl.VertexAttribI4uiv((uint)attr.Location, vals);
            return;
        }

        float* floats = stackalloc float[4];
        floats[0] = 0f;
        floats[1] = 0f;
        floats[2] = 0f;
        floats[3] = 1f;
        if (attr.Format == PreviewVertexAttributeFormat.Unorm8)
        {
            for (int c = 0; c < 4; c++)
            {
                int pos = byteOffset + c;
                floats[c] = pos >= 0 && pos < bytes.Length ? bytes[pos] / 255f : (c == 3 ? 1f : 0f);
            }
        }
        else
        {
            int count = Math.Clamp(attr.ComponentCount, 1, 4);
            for (int c = 0; c < count; c++)
            {
                int pos = byteOffset + c * 4;
                floats[c] = pos >= 0 && pos + 4 <= bytes.Length
                    ? BitConverter.Int32BitsToSingle(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos, 4)))
                    : (c == 3 ? 1f : 0f);
            }
        }
        _gl.VertexAttrib4fv((uint)attr.Location, floats);
    }

    private void PrepareTopology(PreviewPrimitiveTopology topology, int patchVertices)
    {
        if (topology == PreviewPrimitiveTopology.TrianglePatchList && _gl.PatchParameteri != null)
        {
            _gl.PatchParameteri(GlDispatchTable.GL_PATCH_VERTICES, patchVertices > 0 ? patchVertices : 3);
        }
    }

    // -------------------------------------------------------------------------
    // Copy, Resolve, Capability Checks & Readback
    // -------------------------------------------------------------------------

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);

        if (!resolveMultisample && src.Desc.SampleCount == 1 && dst.Desc.SampleCount == 1 &&
            src.Desc.Format == dst.Desc.Format && src.Desc.Width == dst.Desc.Width && src.Desc.Height == dst.Desc.Height &&
            _caps.SupportsCopyImage && _gl.CopyImageSubData != null)
        {
            _gl.CopyImageSubData(src.GlTexture, src.Target, 0, 0, 0, 0,
                dst.GlTexture, dst.Target, 0, 0, 0, 0,
                src.Desc.Width, src.Desc.Height, Math.Min(src.Desc.ArraySize, dst.Desc.ArraySize));
            dst.ShadowDepthMirrorDirty = true;
            return;
        }

        ResetWriteMasksForClear();
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _blitReadFbo);
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _blitDrawFbo);
        bool depth = src.Desc.Format == PreviewTextureFormat.Depth32Float && dst.Desc.Format == src.Desc.Format;
        uint attachment = depth ? GlDispatchTable.GL_DEPTH_ATTACHMENT : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        uint colorBuffer = depth ? GlDispatchTable.GL_NONE : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        if (depth)
        {
            _gl.FramebufferTexture(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, 0, 0);
            _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, 0, 0);
        }
        Attach2DOrMsaa(_blitReadFbo, GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, src, 0, 0);
        Attach2DOrMsaa(_blitDrawFbo, GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, dst, 0, 0);
        _gl.ReadBuffer(colorBuffer);
        _gl.DrawBuffer(colorBuffer);
        _gl.BlitFramebuffer(0, 0, src.Desc.Width, src.Desc.Height, 0, 0, dst.Desc.Width, dst.Desc.Height,
            depth ? GlDispatchTable.GL_DEPTH_BUFFER_BIT : GlDispatchTable.GL_COLOR_BUFFER_BIT, GlDispatchTable.GL_NEAREST);
        if (depth)
        {
            _gl.FramebufferTexture(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, 0, 0);
            _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, 0, 0);
        }
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        dst.ShadowDepthMirrorDirty = true;
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        int w = Math.Max(1, src.Desc.Width >> sourceMip);
        int h = Math.Max(1, src.Desc.Height >> sourceMip);

        if (_caps.SupportsCopyImage && _gl.CopyImageSubData != null && src.Desc.Format == dst.Desc.Format)
        {
            _gl.CopyImageSubData(src.GlTexture, src.Target, sourceMip, 0, 0, sourceSlice,
                dst.GlTexture, dst.Target, destinationMip, 0, 0, destinationSlice,
                w, h, 1);
            dst.ShadowDepthMirrorDirty = true;
            return;
        }

        ResetWriteMasksForClear();
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _blitReadFbo);
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _blitDrawFbo);
        Attach2DOrMsaa(_blitReadFbo, GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, src, sourceMip, sourceSlice);
        Attach2DOrMsaa(_blitDrawFbo, GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, dst, destinationMip, destinationSlice);
        _gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
        _gl.DrawBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
        _gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, GlDispatchTable.GL_COLOR_BUFFER_BIT, GlDispatchTable.GL_NEAREST);
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        dst.ShadowDepthMirrorDirty = true;
    }

    public void RequireMultisampling(PreviewTextureFormat format, int sampleCount)
    {
        if (sampleCount <= 1)
        {
            return;
        }
        if (sampleCount > _caps.MaxMsaaSamples)
        {
            throw new NotSupportedException($"OpenGL context supports at most {_caps.MaxMsaaSamples} MSAA samples (requested {sampleCount} for {format}).");
        }
    }

    public void RequireVertexRenderTargetArrayIndex()
    {
        // Supported either natively via ARB_shader_viewport_layer_array or via synthesized pass-through Geometry Shader on OpenGL 4.1.
    }

    internal bool TryQueuePresentationReadback(GpuTextureHandle source, int width, int height)
    {
        if (HasPendingPresentation)
        {
            return false;
        }
        var tex = GetTexture(source);
        int bytes = checked(width * height * 4);
        if (_presentPackBuffer == 0)
        {
            _presentPackBuffer = _gl.GenBuffer();
        }
        _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, _presentPackBuffer);
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _readFbo);
        try
        {
            if (_presentBytes != bytes)
            {
                _gl.BufferData(GL_PIXEL_PACK_BUFFER, bytes, null, GL_STREAM_READ);
                _presentBytes = bytes;
            }
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, tex.Target, tex.GlTexture, 0);
            _gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
            _gl.ReadPixels(0, 0, width, height, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);
            _gl.CheckError("Queue scene pixels into PBO");
            _presentFence = _gl.FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            if (_presentFence == 0)
            {
                return false;
            }
            _gl.Flush();
            return true;
        }
        finally
        {
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
        }
    }

    internal byte[]? TryCompletePresentationReadback(ulong timeoutNanoseconds = 0)
    {
        if (!HasPendingPresentation)
        {
            return null;
        }
        uint flags = timeoutNanoseconds > 0 ? GL_SYNC_FLUSH_COMMANDS_BIT : 0u;
        uint result = _gl.ClientWaitSync(_presentFence, flags, timeoutNanoseconds);
        if (result == GL_TIMEOUT_EXPIRED)
        {
            return null;
        }
        try
        {
            if (result != GL_ALREADY_SIGNALED && result != GL_CONDITION_SATISFIED)
            {
                return null;
            }
            var pixels = new byte[_presentBytes];
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, _presentPackBuffer);
            fixed (byte* destination = pixels)
            {
                _gl.GetBufferSubData(GL_PIXEL_PACK_BUFFER, 0, pixels.Length, destination);
            }
            _gl.CheckError("Read completed scene PBO");
            return pixels;
        }
        finally
        {
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            _gl.DeleteSync(_presentFence);
            _presentFence = 0;
        }
    }

    internal void CancelPendingPresentationReadback()
    {
        if (_presentFence != 0)
        {
            _gl.DeleteSync(_presentFence);
            _presentFence = 0;
        }
    }

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
        ReadPixelsCore(source, width, height, format, default, allocate: true)!;

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination) =>
        ReadPixelsCore(source, width, height, format, destination, allocate: false);

    private byte[]? ReadPixelsCore(GpuTextureHandle source, int width, int height, PreviewTextureFormat format,
        Span<byte> destination, bool allocate)
    {
        var tex = GetTexture(source);
        if (width <= 0 || width > tex.Desc.Width)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }
        if (height <= 0 || height > tex.Desc.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }
        if (PreviewTextureFormatInfo.IsBlockCompressed(format))
        {
            throw new NotSupportedException($"OpenGL cannot read pixels as compressed blocks ({format}).");
        }

        bool depth = PreviewTextureFormatInfo.IsDepthFormat(tex.Desc.Format);
        if (depth && format == PreviewTextureFormat.R32Float)
        {
            format = PreviewTextureFormat.Depth32Float;
        }
        if (depth != PreviewTextureFormatInfo.IsDepthFormat(format))
        {
            throw new ArgumentException($"Cannot read {tex.Desc.Format} as {format}.", nameof(format));
        }
        var layout = format == tex.Desc.Format ? tex.Format : ResolveTextureFormat(format, srgb: false, out _);
        int byteCount = checked(width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format));
        byte[]? result = null;
        if (allocate)
            destination = result = GC.AllocateUninitializedArray<byte>(byteCount);
        else if (destination.Length < byteCount)
            throw new ArgumentException($"Readback requires {byteCount} bytes.", nameof(destination));
        uint attachment = tex.Desc.Format switch
        {
            PreviewTextureFormat.Depth24Stencil8 => GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT,
            PreviewTextureFormat.Depth32Float => GlDispatchTable.GL_DEPTH_ATTACHMENT,
            _ => GlDispatchTable.GL_COLOR_ATTACHMENT0
        };

        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _readFbo);
        try
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT,
                GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            if (depth)
            {
                _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
                    GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            }
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, tex.Target, tex.GlTexture, 0);
            _gl.ReadBuffer(depth ? GlDispatchTable.GL_NONE : GlDispatchTable.GL_COLOR_ATTACHMENT0);
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
            var profiler = ActiveProfiler is { IsFinalCopy: true } current ? current : null;
            long readStart = 0;
            if (profiler != null)
            {
                profiler.BeginTransfer(byteCount);
                readStart = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            fixed (byte* ptr = destination)
            {
                _gl.ReadPixels(0, 0, width, height, layout.PixelFormat, layout.PixelType, ptr);
            }
            if (profiler != null)
            {
                profiler.SynchronousReadMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(readStart).TotalMilliseconds;
                profiler.EndTransfer();
            }
            _gl.CheckError("ReadPixels");
            return result;
        }
        finally
        {
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
        }
    }

    // -------------------------------------------------------------------------
    // Disposal
    // -------------------------------------------------------------------------

    public void DestroyBuffer(GpuBufferHandle handle)
    {
        if (_disposed || !handle.IsValid || !_buffers.Remove(handle.Id, out var resource))
        {
            return;
        }

        for (int i = 0; i < _boundVertexStreamCount; i++)
        {
            if (ReferenceEquals(_boundVertexStreams[i].Buffer, resource))
            {
                _boundVertexStreams[i] = default;
            }
        }
        if (ReferenceEquals(_boundIndexBuffer, resource))
        {
            _boundIndexBuffer = null;
            _boundIndexByteOffset = 0;
        }

        if (resource.TboTexture != 0)
        {
            _gl.DeleteTexture(resource.TboTexture);
        }
        if (resource.GlBuffer != 0)
        {
            _gl.DeleteBuffer(resource.GlBuffer);
        }
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        if (_disposed || !handle.IsValid || !_graphicsPipelines.Remove(handle.Id, out var pipeline))
        {
            return;
        }

        if (ReferenceEquals(_activeGraphicsPipeline, pipeline))
        {
            _activeGraphicsPipeline = null;
        }
        if (pipeline.Vao != 0)
        {
            _gl.DeleteVertexArray(pipeline.Vao);
        }
        if (pipeline.Program != 0)
        {
            _gl.DeleteProgram(pipeline.Program);
        }
    }

    public void DestroyComputeBuffer(GpuComputeBufferHandle handle)
    {
        if (_disposed || !handle.IsValid || !_computeBuffers.Remove(handle.Id, out var resource))
        {
            return;
        }

        if (resource.TboTexture != 0)
        {
            _gl.DeleteTexture(resource.TboTexture);
        }
        if (resource.GlBuffer != 0)
        {
            _gl.DeleteBuffer(resource.GlBuffer);
        }
    }

    public void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        if (_disposed || !handle.IsValid || !_appendBuffers.Remove(handle.Id, out var resource))
        {
            return;
        }

        if (_activeAppendTarget.Equals(handle))
        {
            _activeAppendTarget = default;
        }
        if (resource.CounterBuffer != 0)
        {
            _gl.DeleteBuffer(resource.CounterBuffer);
        }
        if (resource.DataBuffer != 0)
        {
            _gl.DeleteBuffer(resource.DataBuffer);
        }
    }

    public void DestroyComputePipeline(GpuComputePipelineHandle handle)
    {
        if (_disposed || !handle.IsValid || !_computePipelines.Remove(handle.Id, out var pipeline))
        {
            return;
        }

        if (ReferenceEquals(_activeComputePipeline, pipeline))
        {
            _activeComputePipeline = null;
        }
        foreach (var variant in pipeline.CompiledVariants.Values)
        {
            if (variant.Program != 0)
            {
                _gl.DeleteProgram(variant.Program);
            }
        }
        pipeline.CompiledVariants.Clear();
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        if (_disposed || !handle.IsValid || !_textures.Remove(handle.Id, out var resource))
        {
            return;
        }

        ReleaseTextureHandles(resource);
        if (resource.ShadowDepthMirror != 0)
        {
            _gl.DeleteTexture(resource.ShadowDepthMirror);
        }
        if (resource.GlTexture != 0)
        {
            _gl.DeleteTexture(resource.GlTexture);
        }
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        if (_disposed || !handle.IsValid || !_samplers.Remove(handle.Id, out var resource))
        {
            return;
        }

        if (resource.GlSampler != 0)
        {
            ReleaseSamplerHandles(handle.Id, resource);
            _gl.DeleteSampler(resource.GlSampler);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            using (_context.EnterScope())
            {
                if (_presentSlots != null)
                    foreach (var slot in _presentSlots) slot.Close();
                _gl.UseProgram(0);
                _gl.BindVertexArray(0);
                _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0);

                foreach (var p in _graphicsPipelines.Values)
                {
                    _gl.DeleteVertexArray(p.Vao);
                    _gl.DeleteProgram(p.Program);
                }
                foreach (var cp in _computePipelines.Values)
                {
                    foreach (var v in cp.CompiledVariants.Values)
                    {
                        _gl.DeleteProgram(v.Program);
                    }
                }
                foreach (var t in _textures.Values)
                {
                    ReleaseTextureHandles(t);
                    if (t.ShadowDepthMirror != 0) _gl.DeleteTexture(t.ShadowDepthMirror);
                    _gl.DeleteTexture(t.GlTexture);
                }
                foreach (var s in _samplers.Values) _gl.DeleteSampler(s.GlSampler);
                foreach (var b in _buffers.Values)
                {
                    _gl.DeleteTexture(b.TboTexture);
                    _gl.DeleteBuffer(b.GlBuffer);
                }
                foreach (var cb in _computeBuffers.Values)
                {
                    _gl.DeleteTexture(cb.TboTexture);
                    _gl.DeleteBuffer(cb.GlBuffer);
                }
                foreach (var ab in _appendBuffers.Values)
                {
                    _gl.DeleteBuffer(ab.CounterBuffer);
                    _gl.DeleteBuffer(ab.DataBuffer);
                }

                if (_presentFence != 0)
                {
                    _gl.DeleteSync(_presentFence);
                    _presentFence = 0;
                }
                if (_presentPackBuffer != 0)
                {
                    _gl.DeleteBuffer(_presentPackBuffer);
                    _presentPackBuffer = 0;
                }
                _gl.DeleteVertexArray(_emptyVao);
                _gl.DeleteFramebuffer(_drawFbo);
                _gl.DeleteFramebuffer(_readFbo);
                _gl.DeleteFramebuffer(_blitReadFbo);
                _gl.DeleteFramebuffer(_blitDrawFbo);
            }
        }
        finally
        {
            _graphicsPipelines.Clear();
            _computePipelines.Clear();
            _samplers.Clear();
            _textures.Clear();
            _buffers.Clear();
            _computeBuffers.Clear();
            _appendBuffers.Clear();
            _context.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // GL State & Format Mapping Helpers
    // -------------------------------------------------------------------------

    private void ClearDrawFboAttachments()
    {
        for (uint i = 0; i < 8; i++)
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0 + i, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
        }
        _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
        _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
    }

    private void AttachColorToDrawFbo(uint attachment, GlTextureResource tex, int arraySlice = -1, int mipLevel = 0)
    {
        if (tex.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
        {
            if (arraySlice >= 0)
            {
                _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment,
                    GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + (uint)arraySlice, tex.GlTexture, mipLevel);
            }
            else
            {
                _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, tex.GlTexture, mipLevel);
            }
        }
        else if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
        {
            if (arraySlice >= 0)
            {
                _gl.FramebufferTextureLayer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, tex.GlTexture, mipLevel, arraySlice);
            }
            else
            {
                _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, tex.GlTexture, mipLevel);
            }
        }
        else
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, tex.Target, tex.GlTexture, mipLevel);
        }
    }

    private void AttachDepthToDrawFbo(GlTextureResource tex)
    {
        uint attachment = tex.Desc.Format == PreviewTextureFormat.Depth24Stencil8
            ? GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT
            : GlDispatchTable.GL_DEPTH_ATTACHMENT;
        if (tex.Target == GlDispatchTable.GL_TEXTURE_2D_ARRAY)
        {
            _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, tex.GlTexture, 0);
        }
        else
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, tex.Target, tex.GlTexture, 0);
        }
    }

    private void Attach2DOrMsaa(uint fbo, uint fboTarget, uint attachment, GlTextureResource tex, int mip, int slice)
    {
        if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
        {
            _gl.FramebufferTextureLayer(fboTarget, attachment, tex.GlTexture, mip, slice);
        }
        else if (tex.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
        {
            _gl.FramebufferTexture2D(fboTarget, attachment, GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + (uint)slice, tex.GlTexture, mip);
        }
        else
        {
            _gl.FramebufferTexture2D(fboTarget, attachment, tex.Target, tex.GlTexture, mip);
        }
    }

    private void ApplyGraphicsState(ShaderPreviewState state, IReadOnlyList<PreviewRenderTargetBlendDesc>? targetBlends,
        bool multisample, byte stencilReference, bool frontCounterClockwise = true)
    {
        // Y-negation in clip space reverses screen-space winding; flip FrontFace to GL_CW so FrontCounterClockwise=1 matches D3D11.
        bool ccw = _profile.FlipClipY ? !frontCounterClockwise : frontCounterClockwise;
        _gl.FrontFace(ccw ? GlDispatchTable.GL_CCW : GlDispatchTable.GL_CW);

        if (state.Cull == ShaderPreviewCull.Off)
        {
            _gl.Disable(GlDispatchTable.GL_CULL_FACE);
        }
        else
        {
            _gl.Enable(GlDispatchTable.GL_CULL_FACE);
            _gl.CullFace(state.Cull == ShaderPreviewCull.Front ? GlDispatchTable.GL_FRONT : GlDispatchTable.GL_BACK);
        }

        if (state.ZClip)
        {
            _gl.Disable(GlDispatchTable.GL_DEPTH_CLAMP);
        }
        else
        {
            _gl.Enable(GlDispatchTable.GL_DEPTH_CLAMP);
        }

        if (state.OffsetFactor != 0f || state.OffsetUnits != 0)
        {
            _gl.Enable(GlDispatchTable.GL_POLYGON_OFFSET_FILL);
            _gl.PolygonOffset(state.OffsetFactor, state.OffsetUnits);
        }
        else
        {
            _gl.Disable(GlDispatchTable.GL_POLYGON_OFFSET_FILL);
        }

        if (multisample) _gl.Enable(GlDispatchTable.GL_MULTISAMPLE);
        else _gl.Disable(GlDispatchTable.GL_MULTISAMPLE);

        if (state.AlphaToMask) _gl.Enable(GlDispatchTable.GL_SAMPLE_ALPHA_TO_COVERAGE);
        else _gl.Disable(GlDispatchTable.GL_SAMPLE_ALPHA_TO_COVERAGE);

        bool depthEnabled = state.ZWrite || state.ZTest != ShaderPreviewDepth.Off;
        if (depthEnabled)
        {
            _gl.Enable(GlDispatchTable.GL_DEPTH_TEST);
            _gl.DepthMask(state.ZWrite ? (byte)1 : (byte)0);
            _gl.DepthFunc(MapDepthFunc(state.ZTest));
        }
        else
        {
            _gl.Disable(GlDispatchTable.GL_DEPTH_TEST);
            _gl.DepthMask(0);
        }

        if (state.Stencil is { } st)
        {
            _gl.Enable(GlDispatchTable.GL_STENCIL_TEST);
            _gl.StencilFuncSeparate(GlDispatchTable.GL_FRONT, MapDepthFunc(st.Front.Function), stencilReference, st.ReadMask);
            _gl.StencilOpSeparate(GlDispatchTable.GL_FRONT, MapStencilOp(st.Front.Fail), MapStencilOp(st.Front.DepthFail), MapStencilOp(st.Front.Pass));
            _gl.StencilFuncSeparate(GlDispatchTable.GL_BACK, MapDepthFunc(st.Back.Function), stencilReference, st.ReadMask);
            _gl.StencilOpSeparate(GlDispatchTable.GL_BACK, MapStencilOp(st.Back.Fail), MapStencilOp(st.Back.DepthFail), MapStencilOp(st.Back.Pass));
            _gl.StencilMaskSeparate(GlDispatchTable.GL_FRONT_AND_BACK, st.WriteMask);
        }
        else
        {
            _gl.Disable(GlDispatchTable.GL_STENCIL_TEST);
        }

        // Always apply global state baseline to all draw buffers first so unspecified MRT slots never leak stale per-RT state.
        byte mask = state.ColorMask;
        _gl.ColorMask(
            (mask & 1) != 0 ? (byte)1 : (byte)0,
            (mask & 2) != 0 ? (byte)1 : (byte)0,
            (mask & 4) != 0 ? (byte)1 : (byte)0,
            (mask & 8) != 0 ? (byte)1 : (byte)0);

        if (state.Blend)
        {
            _gl.Enable(GlDispatchTable.GL_BLEND);
            _gl.BlendFuncSeparate(
                MapBlendFactor(state.Source, alpha: false),
                MapBlendFactor(state.Destination, alpha: false),
                MapBlendFactor(state.SourceAlpha, alpha: true),
                MapBlendFactor(state.DestinationAlpha, alpha: true));
            _gl.BlendEquationSeparate(MapBlendOp(state.Operation), MapBlendOp(state.AlphaOperation));
        }
        else
        {
            _gl.Disable(GlDispatchTable.GL_BLEND);
        }

        if (targetBlends is { Count: > 0 } && _supportsPerTargetBlend)
        {
            int count = Math.Min(8, targetBlends.Count);
            for (int i = 0; i < count; i++)
            {
                var rt = targetBlends[i];
                byte rtMask = rt.ColorMask;
                _glColorMaski((uint)i,
                    (rtMask & 1) != 0 ? (byte)1 : (byte)0,
                    (rtMask & 2) != 0 ? (byte)1 : (byte)0,
                    (rtMask & 4) != 0 ? (byte)1 : (byte)0,
                    (rtMask & 8) != 0 ? (byte)1 : (byte)0);
                if (rt.Blend)
                {
                    _glEnablei(GlDispatchTable.GL_BLEND, (uint)i);
                    _glBlendFuncSeparatei((uint)i,
                        MapBlendFactor(rt.Source, alpha: false),
                        MapBlendFactor(rt.Destination, alpha: false),
                        MapBlendFactor(rt.SourceAlpha, alpha: true),
                        MapBlendFactor(rt.DestinationAlpha, alpha: true));
                    _glBlendEquationSeparatei((uint)i, MapBlendOp(rt.Operation), MapBlendOp(rt.AlphaOperation));
                }
                else
                {
                    _glDisablei(GlDispatchTable.GL_BLEND, (uint)i);
                }
            }
        }
    }

    private GlTextureFormatInfo ResolveTextureFormat(PreviewTextureFormat format, bool srgb, out bool needsCpuDecode)
    {
        needsCpuDecode = false;
        switch (format)
        {
            case PreviewTextureFormat.Rgba32Float:
                return new(GlDispatchTable.GL_RGBA32F, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_FLOAT, false);
            case PreviewTextureFormat.Rgba16Float:
                return new(GlDispatchTable.GL_RGBA16F, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.R11G11B10Float:
                return new(GlDispatchTable.GL_R11F_G11F_B10F, GlDispatchTable.GL_RGB, GlDispatchTable.GL_UNSIGNED_INT_10F_11F_11F_REV, false);
            case PreviewTextureFormat.Rgba8Unorm:
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Rg16Float:
                return new(GlDispatchTable.GL_RG16F, GlDispatchTable.GL_RG, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.Depth32Float:
                return new(GlDispatchTable.GL_DEPTH_COMPONENT32F, GlDispatchTable.GL_DEPTH_COMPONENT, GlDispatchTable.GL_FLOAT, false);
            case PreviewTextureFormat.R32Float:
                return new(GlDispatchTable.GL_R32F, GlDispatchTable.GL_RED, GlDispatchTable.GL_FLOAT, false);
            case PreviewTextureFormat.Depth24Stencil8:
                return new(GlDispatchTable.GL_DEPTH24_STENCIL8, GlDispatchTable.GL_DEPTH_STENCIL, GlDispatchTable.GL_UNSIGNED_INT_24_8, false);
            case PreviewTextureFormat.Rg8Unorm:
                return new(GlDispatchTable.GL_RG8, GlDispatchTable.GL_RG, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.R16Float:
                return new(GlDispatchTable.GL_R16F, GlDispatchTable.GL_RED, GlDispatchTable.GL_HALF_FLOAT, false);
            case PreviewTextureFormat.R16Unorm:
                return new(GlDispatchTable.GL_R16, GlDispatchTable.GL_RED, GlDispatchTable.GL_UNSIGNED_SHORT, false);
            case PreviewTextureFormat.R8Unorm:
                return new(GlDispatchTable.GL_R8, GlDispatchTable.GL_RED, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.A8Unorm:
                return new(GlDispatchTable.GL_R8, GlDispatchTable.GL_RED, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.B5G6R5Unorm:
                return new(GlDispatchTable.GL_RGB565, GlDispatchTable.GL_RGB, GlDispatchTable.GL_UNSIGNED_SHORT_5_6_5, false);
            case PreviewTextureFormat.Bgra8Unorm:
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.B4G4R4A4Unorm:
                return new(GlDispatchTable.GL_RGBA4, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_SHORT_4_4_4_4_REV, false);
            case PreviewTextureFormat.Bc1Unorm:
                if (_caps.SupportsS3tc) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT1_EXT : GlDispatchTable.GL_COMPRESSED_RGBA_S3TC_DXT1_EXT, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc2Unorm:
                if (_caps.SupportsS3tc) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT3_EXT : GlDispatchTable.GL_COMPRESSED_RGBA_S3TC_DXT3_EXT, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc3Unorm:
                if (_caps.SupportsS3tc) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT5_EXT : GlDispatchTable.GL_COMPRESSED_RGBA_S3TC_DXT5_EXT, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc4Unorm:
                if (_caps.SupportsRgtc) return new(GlDispatchTable.GL_COMPRESSED_RED_RGTC1, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc5Unorm:
                if (_caps.SupportsRgtc) return new(GlDispatchTable.GL_COMPRESSED_RG_RGTC2, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc6hUf16:
                if (_caps.SupportsBptc) return new(GlDispatchTable.GL_COMPRESSED_RGB_BPTC_UNSIGNED_FLOAT, 0, 0, true);
                needsCpuDecode = true;
                return new(GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            case PreviewTextureFormat.Bc7Unorm:
                if (_caps.SupportsBptc) return new(srgb ? GlDispatchTable.GL_COMPRESSED_SRGB_ALPHA_BPTC_UNORM : GlDispatchTable.GL_COMPRESSED_RGBA_BPTC_UNORM, 0, 0, true);
                needsCpuDecode = true;
                return new(srgb ? GlDispatchTable.GL_SRGB8_ALPHA8 : GlDispatchTable.GL_RGBA8, GlDispatchTable.GL_BGRA, GlDispatchTable.GL_UNSIGNED_BYTE, false);
            default:
                throw new NotSupportedException($"Unsupported preview texture format {format}.");
        }
    }

    private static uint ResolveTextureTarget(PreviewTextureDesc desc)
    {
        if (desc.SampleCount > 1)
        {
            return GlDispatchTable.GL_TEXTURE_2D_MULTISAMPLE;
        }
        return desc.Dimension switch
        {
            ShaderPreviewTextureDimension.Texture2D => GlDispatchTable.GL_TEXTURE_2D,
            ShaderPreviewTextureDimension.Texture3D => GlDispatchTable.GL_TEXTURE_3D,
            ShaderPreviewTextureDimension.Cube => GlDispatchTable.GL_TEXTURE_CUBE_MAP,
            ShaderPreviewTextureDimension.Texture2DArray => GlDispatchTable.GL_TEXTURE_2D_ARRAY,
            ShaderPreviewTextureDimension.TextureCubeArray => GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY,
            _ => throw new ArgumentOutOfRangeException(nameof(desc.Dimension))
        };
    }

    private uint MapBufferTarget(PreviewBufferKind kind) => kind switch
    {
        PreviewBufferKind.Vertex => GlDispatchTable.GL_ARRAY_BUFFER,
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => GlDispatchTable.GL_ELEMENT_ARRAY_BUFFER,
        PreviewBufferKind.Constant => GlDispatchTable.GL_UNIFORM_BUFFER,
        PreviewBufferKind.StructuredShaderResource => _profile.SupportsShaderStorageBuffers
            ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER
            : GlDispatchTable.GL_TEXTURE_BUFFER,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static uint MapTopology(PreviewPrimitiveTopology topology) => topology switch
    {
        PreviewPrimitiveTopology.TriangleList => GlDispatchTable.GL_TRIANGLES,
        PreviewPrimitiveTopology.TrianglePatchList => GlDispatchTable.GL_PATCHES,
        PreviewPrimitiveTopology.PointList => GlDispatchTable.GL_POINTS,
        _ => throw new ArgumentOutOfRangeException(nameof(topology))
    };

    private static uint MapDepthFunc(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Never => GlDispatchTable.GL_NEVER,
        ShaderPreviewDepth.Less => GlDispatchTable.GL_LESS,
        ShaderPreviewDepth.Equal => GlDispatchTable.GL_EQUAL,
        ShaderPreviewDepth.LEqual => GlDispatchTable.GL_LEQUAL,
        ShaderPreviewDepth.Greater => GlDispatchTable.GL_GREATER,
        ShaderPreviewDepth.NotEqual => GlDispatchTable.GL_NOTEQUAL,
        ShaderPreviewDepth.GEqual => GlDispatchTable.GL_GEQUAL,
        ShaderPreviewDepth.Always or ShaderPreviewDepth.Off => GlDispatchTable.GL_ALWAYS,
        _ => GlDispatchTable.GL_LEQUAL
    };

    private static uint MapStencilOp(ShaderPreviewStencilOp op) => op switch
    {
        ShaderPreviewStencilOp.Keep => GlDispatchTable.GL_KEEP,
        ShaderPreviewStencilOp.Zero => GlDispatchTable.GL_ZERO,
        ShaderPreviewStencilOp.Replace => GlDispatchTable.GL_REPLACE,
        ShaderPreviewStencilOp.IncrSat => GlDispatchTable.GL_INCR,
        ShaderPreviewStencilOp.DecrSat => GlDispatchTable.GL_DECR,
        ShaderPreviewStencilOp.Invert => GlDispatchTable.GL_INVERT,
        ShaderPreviewStencilOp.IncrWrap => GlDispatchTable.GL_INCR_WRAP,
        ShaderPreviewStencilOp.DecrWrap => GlDispatchTable.GL_DECR_WRAP,
        _ => GlDispatchTable.GL_KEEP
    };

    private static uint MapBlendFactor(ShaderPreviewBlend factor, bool alpha) => factor switch
    {
        ShaderPreviewBlend.Zero => GlDispatchTable.GL_ZERO,
        ShaderPreviewBlend.One => GlDispatchTable.GL_ONE,
        ShaderPreviewBlend.SrcColor => alpha ? GlDispatchTable.GL_SRC_ALPHA : GlDispatchTable.GL_SRC_COLOR,
        ShaderPreviewBlend.OneMinusSrcColor => alpha ? GlDispatchTable.GL_ONE_MINUS_SRC_ALPHA : GlDispatchTable.GL_ONE_MINUS_SRC_COLOR,
        ShaderPreviewBlend.DstColor => alpha ? GlDispatchTable.GL_DST_ALPHA : GlDispatchTable.GL_DST_COLOR,
        ShaderPreviewBlend.OneMinusDstColor => alpha ? GlDispatchTable.GL_ONE_MINUS_DST_ALPHA : GlDispatchTable.GL_ONE_MINUS_DST_COLOR,
        ShaderPreviewBlend.SrcAlpha => GlDispatchTable.GL_SRC_ALPHA,
        ShaderPreviewBlend.OneMinusSrcAlpha => GlDispatchTable.GL_ONE_MINUS_SRC_ALPHA,
        ShaderPreviewBlend.DstAlpha => GlDispatchTable.GL_DST_ALPHA,
        ShaderPreviewBlend.OneMinusDstAlpha => GlDispatchTable.GL_ONE_MINUS_DST_ALPHA,
        ShaderPreviewBlend.SrcAlphaSaturate => alpha ? GlDispatchTable.GL_ONE : GlDispatchTable.GL_SRC_ALPHA_SATURATE,
        _ => throw new NotSupportedException($"Unsupported blend factor {factor}.")
    };

    private static uint MapBlendOp(ShaderPreviewBlendOp op) => op switch
    {
        ShaderPreviewBlendOp.Add => GlDispatchTable.GL_FUNC_ADD,
        ShaderPreviewBlendOp.Sub => GlDispatchTable.GL_FUNC_SUBTRACT,
        ShaderPreviewBlendOp.RevSub => GlDispatchTable.GL_FUNC_REVERSE_SUBTRACT,
        ShaderPreviewBlendOp.Min => GlDispatchTable.GL_MIN,
        ShaderPreviewBlendOp.Max => GlDispatchTable.GL_MAX,
        _ => GlDispatchTable.GL_FUNC_ADD
    };

    private static ShaderPreviewProgramKind MapFromDxbcStage(DxbcShaderStage stage) => stage switch
    {
        DxbcShaderStage.Pixel => ShaderPreviewProgramKind.Pixel,
        DxbcShaderStage.Vertex => ShaderPreviewProgramKind.Vertex,
        DxbcShaderStage.Geometry => ShaderPreviewProgramKind.Geometry,
        DxbcShaderStage.Hull => ShaderPreviewProgramKind.Hull,
        DxbcShaderStage.Domain => ShaderPreviewProgramKind.Domain,
        DxbcShaderStage.Compute => ShaderPreviewProgramKind.Compute,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private static DxbcImageFormat MapToDxbcImageFormat(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Rgba32Float => DxbcImageFormat.Rgba32Float,
        PreviewTextureFormat.Rgba16Float => DxbcImageFormat.Rgba16Float,
        PreviewTextureFormat.Rgba8Unorm => DxbcImageFormat.Rgba8Unorm,
        PreviewTextureFormat.Rg16Float => DxbcImageFormat.Rg16Float,
        PreviewTextureFormat.R32Float => DxbcImageFormat.R32Float,
        PreviewTextureFormat.Rg8Unorm => DxbcImageFormat.Rg8Unorm,
        PreviewTextureFormat.R16Float => DxbcImageFormat.R16Float,
        PreviewTextureFormat.R16Unorm => DxbcImageFormat.R16Unorm,
        PreviewTextureFormat.R8Unorm => DxbcImageFormat.R8Unorm,
        PreviewTextureFormat.A8Unorm => DxbcImageFormat.A8Unorm,
        _ => throw new NotSupportedException($"Texture format {format} is not supported as a compute image.")
    };

    private static uint MapImageInternalFormat(DxbcImageFormat format) => format switch
    {
        DxbcImageFormat.Rgba32Float => GlDispatchTable.GL_RGBA32F,
        DxbcImageFormat.Rgba16Float => GlDispatchTable.GL_RGBA16F,
        DxbcImageFormat.Rgba8Unorm => GlDispatchTable.GL_RGBA8,
        DxbcImageFormat.Rg16Float => GlDispatchTable.GL_RG16F,
        DxbcImageFormat.R32Float => GlDispatchTable.GL_R32F,
        DxbcImageFormat.Rg8Unorm => GlDispatchTable.GL_RG8,
        DxbcImageFormat.R16Float => GlDispatchTable.GL_R16F,
        DxbcImageFormat.R16Unorm => GlDispatchTable.GL_R16,
        DxbcImageFormat.R8Unorm => GlDispatchTable.GL_R8,
        DxbcImageFormat.A8Unorm => GlDispatchTable.GL_R8,
        _ => GlDispatchTable.GL_RGBA16F
    };

    // -------------------------------------------------------------------------
    // Resource Table Lookups & Records
    // -------------------------------------------------------------------------

    private GlBufferResource GetBuffer(GpuBufferHandle handle) =>
        _buffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU buffer handle {handle.Id}.");

    private GlComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle) =>
        _computeBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU compute buffer handle {handle.Id}.");

    private GlAppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle) =>
        _appendBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU append buffer handle {handle.Id}.");

    private GlTextureResource GetTexture(GpuTextureHandle handle) =>
        _textures.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU texture handle {handle.Id}.");

    private GlSamplerResource GetSampler(GpuSamplerHandle handle) =>
        _samplers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU sampler handle {handle.Id}.");

    private GlGraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle) =>
        _graphicsPipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU graphics pipeline handle {handle.Id}.");

    private GlComputePipelineResource GetComputePipeline(GpuComputePipelineHandle handle) =>
        _computePipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU compute pipeline handle {handle.Id}.");

    private readonly record struct GlTextureFormatInfo(uint InternalFormat, uint PixelFormat, uint PixelType, bool IsCompressed);
    private readonly record struct VertexAttributeSlot(int Location, int ComponentCount, int ByteOffset, int InputSlot, PreviewVertexAttributeFormat Format, DxbcComponentType ComponentType);
    private readonly record struct BoundVertexStream(GlBufferResource? Buffer, int Stride, int Offset);
    private readonly record struct BoundConstantBuffer(GpuBufferHandle Handle, int ByteOffset, int ByteSize);

    private readonly record struct BoundStructuredSource(
        GpuBufferHandle Buffer,
        GpuComputeBufferHandle ComputeBuffer,
        GpuAppendBufferHandle AppendBuffer)
    {
        internal static BoundStructuredSource FromBuffer(GpuBufferHandle handle) => new(handle, default, default);
        internal static BoundStructuredSource FromComputeBuffer(GpuComputeBufferHandle handle) => new(default, handle, default);
        internal static BoundStructuredSource FromAppendBuffer(GpuAppendBufferHandle handle) => new(default, default, handle);
    }

    private sealed class GlBufferResource
    {
        internal GlBufferResource(uint glBuffer, uint tboTexture, PreviewBufferKind kind, int byteSize, int structureStride, bool mutable, byte[]? cpuShadow)
        {
            GlBuffer = glBuffer;
            TboTexture = tboTexture;
            Kind = kind;
            ByteSize = byteSize;
            StructureStride = structureStride;
            Mutable = mutable;
            CpuShadow = cpuShadow;
        }

        internal uint GlBuffer { get; }
        internal uint TboTexture { get; set; }
        internal PreviewBufferKind Kind { get; }
        internal int ByteSize { get; set; }
        internal int StructureStride { get; }
        internal bool Mutable { get; }
        internal byte[]? CpuShadow { get; set; }
        internal byte[]? ConstantReadbackCache { get; set; }
    }

    private sealed class GlComputeBufferResource
    {
        internal GlComputeBufferResource(uint glBuffer, uint tboTexture, int elementCount, int elementStride, int byteSize)
        {
            GlBuffer = glBuffer;
            TboTexture = tboTexture;
            ElementCount = elementCount;
            ElementStride = elementStride;
            ByteSize = byteSize;
        }

        internal uint GlBuffer { get; }
        internal uint TboTexture { get; set; }
        internal int ElementCount { get; }
        internal int ElementStride { get; }
        internal int ByteSize { get; }
    }

    private uint EnsureShadowDepthMirror(GlTextureResource tex)
    {
        if (tex.ShadowDepthMirror == 0)
        {
            uint mirror = _gl.GenTexture();
            _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, mirror);
            _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_BASE_LEVEL, 0);
            _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MAX_LEVEL, 0);
            _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_LINEAR);
            _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_LINEAR);
            _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
            _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
            tex.ShadowDepthMirror = mirror;
            tex.ShadowDepthMirrorDirty = true;
        }

        if (tex.ShadowDepthMirrorDirty)
        {
            var data = new float[checked(tex.Desc.Width * tex.Desc.Height)];
            _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, tex.GlTexture);
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
            fixed (float* ptr = data)
            {
                _gl.GetTexImage(GlDispatchTable.GL_TEXTURE_2D, 0, GlDispatchTable.GL_RED, GlDispatchTable.GL_FLOAT, ptr);
            }
            _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, tex.ShadowDepthMirror);
            _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);
            fixed (float* ptr = data)
            {
                _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, (int)GlDispatchTable.GL_DEPTH_COMPONENT32F,
                    tex.Desc.Width, tex.Desc.Height, 0, GlDispatchTable.GL_DEPTH_COMPONENT, GlDispatchTable.GL_FLOAT, ptr);
            }
            tex.ShadowDepthMirrorDirty = false;
        }

        return tex.ShadowDepthMirror;
    }

    private sealed record GlAppendBufferResource(uint DataBuffer, uint CounterBuffer, int Capacity, int ElementStride);

    private sealed class GlTextureResource
    {
        internal GlTextureResource(uint glTexture, uint target, PreviewTextureDesc desc, GlTextureFormatInfo format)
        {
            GlTexture = glTexture;
            Target = target;
            Desc = desc;
            Format = format;
        }

        internal uint GlTexture { get; }
        internal Dictionary<int, ulong>? ResidentHandles { get; set; }
        internal bool IsLayerView { get; init; }
        internal uint Target { get; }
        internal PreviewTextureDesc Desc { get; }
        internal GlTextureFormatInfo Format { get; }
        internal uint ShadowDepthMirror { get; set; }
        internal bool ShadowDepthMirrorDirty { get; set; }
    }
    private sealed record GlSamplerResource(uint GlSampler, PreviewSamplerDesc Desc)
    {
        internal HashSet<GlTextureResource>? ResidentTextures { get; set; }
    }

    private sealed record GlGraphicsPipelineResource(
        uint Program,
        uint Vao,
        PreviewGraphicsPipelineDesc Desc,
        TranslatedGraphicsProgram Translated,
        VertexAttributeSlot[] VertexAttributes,
        BindlessUniform[]? Bindless);

    private sealed record GlCompiledComputeVariant(uint Program, TranslatedComputeProgram Translated);

    private sealed class GlComputePipelineResource
    {
        internal GlComputePipelineResource(PreviewComputePipelineDesc desc, DxbcProgram parsedProgram)
        {
            Desc = desc;
            ParsedProgram = parsedProgram;
        }

        internal PreviewComputePipelineDesc Desc { get; }
        internal DxbcProgram ParsedProgram { get; }
        internal Dictionary<string, GlCompiledComputeVariant> CompiledVariants { get; } = new(StringComparer.Ordinal);
    }
}
