using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

using static AssetStudio.Avalonia.Services.OpenGl.OpenGlConversions;
namespace AssetStudio.Avalonia.Services.OpenGl;

/// <summary>
/// Cross-platform native OpenGL Core Profile backend implementing <see cref="IShaderPreviewDevice"/>
/// for Linux (EGL 1.5 surfaceless / GLX fallback) and macOS (CGL 4.1 Core).
/// Translates Unity DXBC SM4/SM5 shaders to GLSL via <see cref="DxbcToGlslTranslator"/> and transparently
/// falls back to <see cref="DxbcComputeInterpreter"/> on OpenGL 4.1 contexts without GL compute shaders.
/// </summary>
internal sealed unsafe partial class OpenGlPreviewDevice : IShaderPreviewDevice
{
    private const uint GL_SYNC_GPU_COMMANDS_COMPLETE = 0x9117;
    private const uint GL_BYTE = 0x1400;
    private const uint GL_TEXTURE_1D = 0x0DE0;
    private const uint GL_TEXTURE_1D_ARRAY = 0x8C18;
    private const uint GL_TEXTURE_2D_MULTISAMPLE_ARRAY = 0x9102;
    private const uint GL_RGBA_INTEGER = 0x8D99;
    private const uint GL_RGBA8UI = 0x8D7C;
    private const uint GL_RGBA8I = 0x8D8E;
    private const int ZeroFallbackBufferBytes = 65536;

    private readonly OpenGlOffscreenContext _context;
    private readonly GlDispatchTable _gl;
    private readonly OpenGlContextCapabilities _caps;
    private readonly GlslTargetProfile _profile;

    private readonly uint _drawFbo;
    private readonly uint _readFbo;
    private readonly uint _blitReadFbo;
    private readonly uint _blitDrawFbo;
    private readonly uint _emptyVao;
    private readonly OpenGlResourceTable _resources;
    private readonly OpenGlBufferAllocator _bufferAllocator;
    private readonly OpenGlTextureUploader _textureUploader;
    private readonly OpenGlPipelineCompiler _pipelines;
    private readonly OpenGlReadback _readback;
    internal bool HasPendingPresentation => _readback.HasPendingPresentation;

    private readonly delegate* unmanaged<uint, uint, void> _glEnablei;
    private readonly delegate* unmanaged<uint, uint, void> _glDisablei;
    private readonly delegate* unmanaged<uint, byte, byte, byte, byte, void> _glColorMaski;
    private readonly delegate* unmanaged<uint, uint, uint, uint, uint, void> _glBlendFuncSeparatei;
    private readonly delegate* unmanaged<uint, uint, uint, void> _glBlendEquationSeparatei;
    private readonly delegate* unmanaged<uint, int, int, int, int, uint, uint, void*, void> _glTexImage1D;
    private readonly delegate* unmanaged<uint, int, uint, int, int, int, byte, void> _glTexImage3DMultisample;
    private readonly bool _supportsPerTargetBlend;

    private uint _zeroFallbackBuffer;
    private uint _zeroFallbackUavBuffer;
    private uint _zeroFallbackTbo;
    private readonly Dictionary<ZeroFallbackTextureKey, (uint Texture, long Bytes)> _zeroFallbackTextures = new();
    private long _zeroFallbackTextureBytes;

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

    public PreviewMemoryMetrics CaptureMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return CaptureDetailedMemoryMetrics().ToPreviewMemoryMetrics();
    }

    public GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long zeroBufBytes = _zeroFallbackBuffer != 0 ? ZeroFallbackBufferBytes : 0L;
        long zeroUavBytes = _zeroFallbackUavBuffer != 0 ? ZeroFallbackBufferBytes : 0L;
        return _resources.CaptureDetailedMemoryMetrics(
            _readback.ReservedBytes,
            zeroBufBytes,
            zeroUavBytes,
            _zeroFallbackTextureBytes);
    }

    public GpuFragmentationMetrics QueryFragmentationMetrics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long zeroFallbackBytes = OpenGlMemoryMath.SaturatingAdd(
            OpenGlMemoryMath.SaturatingAdd(
                _zeroFallbackBuffer != 0 ? ZeroFallbackBufferBytes : 0L,
                _zeroFallbackUavBuffer != 0 ? ZeroFallbackBufferBytes : 0L),
            _zeroFallbackTextureBytes);
        return _resources.QueryFragmentationMetrics(_readback.LogicalBytes, _readback.ReservedBytes, zeroFallbackBytes);
    }

    public GpuMemoryBudgetInfo QueryMemoryBudget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var now = DateTimeOffset.UtcNow;
        string adapterName = string.IsNullOrWhiteSpace(_caps.Renderer) ? _caps.Vendor : _caps.Renderer;
        var architecture = _caps.MemoryArchitecture;
        bool isUma = architecture == GpuMemoryArchitecture.UnifiedMemory;
        var detailed = CaptureDetailedMemoryMetrics();
        long trackedUsage = detailed.TotalTrackedDeviceBytes;

        if (_caps.SupportsNvxGpuMemoryInfo || _caps.SupportsAtiMeminfo)
        {
            using (_context.EnterScope())
            {
                if (_caps.SupportsNvxGpuMemoryInfo)
                {
                    _gl.DrainErrors();
                    int dedicatedKb = _gl.GetInteger(GlDispatchTable.GL_GPU_MEMORY_INFO_DEDICATED_VIDMEM_NVX);
                    int totalAvailKb = _gl.GetInteger(GlDispatchTable.GL_GPU_MEMORY_INFO_TOTAL_AVAILABLE_MEMORY_NVX);
                    int currentAvailKb = _gl.GetInteger(GlDispatchTable.GL_GPU_MEMORY_INFO_CURRENT_AVAILABLE_VIDMEM_NVX);
                    int evictedKb = _gl.GetInteger(GlDispatchTable.GL_GPU_MEMORY_INFO_EVICTED_MEMORY_NVX);
                    uint err = _gl.GetError();
                    if (err != GlDispatchTable.GL_NO_ERROR)
                    {
                        _gl.DrainErrors();
                    }
                    else if (dedicatedKb > 0 || totalAvailKb > 0)
                    {
                        long dedicatedBytes = dedicatedKb > 0 ? dedicatedKb * 1024L : 0L;
                        long totalAvailBytes = totalAvailKb > 0 ? totalAvailKb * 1024L : 0L;
                        long currentAvailBytes = currentAvailKb >= 0 ? currentAvailKb * 1024L : 0L;
                        long evictedBytes = evictedKb > 0 ? evictedKb * 1024L : 0L;

                        if (isUma)
                        {
                            long localBudget = totalAvailBytes > 0L ? totalAvailBytes : dedicatedBytes;
                            long localUsage = localBudget > 0L
                                ? Math.Max(0L, localBudget - Math.Min(localBudget, currentAvailBytes))
                                : trackedUsage;
                            long nonLocalUsage = Math.Min(evictedBytes, localUsage);
                            return new GpuMemoryBudgetInfo(
                                BackendKind: GpuBackendKind.OpenGL,
                                BackendName: BackendName,
                                AdapterName: adapterName,
                                AdapterLuid: 0L,
                                Architecture: architecture,
                                BudgetQuerySupported: true,
                                BudgetSource: "GL_NVX_gpu_memory_info",
                                LocalBudgetBytes: localBudget,
                                LocalUsageBytes: localUsage,
                                DedicatedVideoMemoryBytes: dedicatedBytes,
                                NonLocalBudgetBytes: localBudget,
                                NonLocalUsageBytes: nonLocalUsage,
                                SharedSystemMemoryBytes: localBudget,
                                SystemRamOverlapBytes: nonLocalUsage,
                                CapturedUtc: now);
                        }
                        else
                        {
                            long localBudget = dedicatedBytes > 0L ? dedicatedBytes : totalAvailBytes;
                            long localUsage = dedicatedBytes > 0L
                                ? Math.Max(0L, dedicatedBytes - Math.Min(dedicatedBytes, currentAvailBytes))
                                : trackedUsage;
                            long sharedBytes = dedicatedBytes > 0L && totalAvailBytes > dedicatedBytes
                                ? totalAvailBytes - dedicatedBytes
                                : 0L;
                            return new GpuMemoryBudgetInfo(
                                BackendKind: GpuBackendKind.OpenGL,
                                BackendName: BackendName,
                                AdapterName: adapterName,
                                AdapterLuid: 0L,
                                Architecture: architecture,
                                BudgetQuerySupported: true,
                                BudgetSource: "GL_NVX_gpu_memory_info",
                                LocalBudgetBytes: localBudget,
                                LocalUsageBytes: localUsage,
                                DedicatedVideoMemoryBytes: dedicatedBytes,
                                NonLocalBudgetBytes: sharedBytes,
                                NonLocalUsageBytes: evictedBytes,
                                SharedSystemMemoryBytes: sharedBytes,
                                SystemRamOverlapBytes: 0L,
                                CapturedUtc: now);
                        }
                    }
                }

                if (_caps.SupportsAtiMeminfo)
                {
                    _gl.DrainErrors();
                    int* vboInfo = stackalloc int[4];
                    int* texInfo = stackalloc int[4];
                    int* rbInfo = stackalloc int[4];
                    _gl.GetIntegerv(GlDispatchTable.GL_VBO_FREE_MEMORY_ATI, vboInfo);
                    _gl.GetIntegerv(GlDispatchTable.GL_TEXTURE_FREE_MEMORY_ATI, texInfo);
                    _gl.GetIntegerv(GlDispatchTable.GL_RENDERBUFFER_FREE_MEMORY_ATI, rbInfo);
                    uint err = _gl.GetError();
                    if (err != GlDispatchTable.GL_NO_ERROR)
                    {
                        _gl.DrainErrors();
                    }
                    else
                    {
                        int freeDedicatedKb = Math.Max(vboInfo[0], Math.Max(texInfo[0], rbInfo[0]));
                        int freeAuxKb = Math.Max(vboInfo[2], Math.Max(texInfo[2], rbInfo[2]));
                        if (freeDedicatedKb > 0 || freeAuxKb > 0)
                        {
                            long freeDedicatedBytes = freeDedicatedKb > 0 ? freeDedicatedKb * 1024L : 0L;
                            long freeAuxBytes = freeAuxKb > 0 ? freeAuxKb * 1024L : 0L;
                            long localBudget = OpenGlMemoryMath.SaturatingAdd(freeDedicatedBytes, trackedUsage);
                            long sharedBytes = isUma
                                ? OpenGlMemoryMath.SaturatingAdd(Math.Max(freeDedicatedBytes, freeAuxBytes), trackedUsage)
                                : freeAuxBytes;
                            return new GpuMemoryBudgetInfo(
                                BackendKind: GpuBackendKind.OpenGL,
                                BackendName: BackendName,
                                AdapterName: adapterName,
                                AdapterLuid: 0L,
                                Architecture: architecture,
                                BudgetQuerySupported: true,
                                BudgetSource: "GL_ATI_meminfo",
                                LocalBudgetBytes: localBudget,
                                LocalUsageBytes: trackedUsage,
                                DedicatedVideoMemoryBytes: isUma ? 0L : localBudget,
                                NonLocalBudgetBytes: sharedBytes,
                                NonLocalUsageBytes: 0L,
                                SharedSystemMemoryBytes: sharedBytes,
                                SystemRamOverlapBytes: 0L,
                                CapturedUtc: now);
                        }
                    }
                }
            }
        }

        return new GpuMemoryBudgetInfo(
            BackendKind: GpuBackendKind.OpenGL,
            BackendName: BackendName,
            AdapterName: adapterName,
            AdapterLuid: 0L,
            Architecture: architecture,
            BudgetQuerySupported: false,
            BudgetSource: "TrackedFallback",
            LocalBudgetBytes: 0L,
            LocalUsageBytes: trackedUsage,
            DedicatedVideoMemoryBytes: 0L,
            NonLocalBudgetBytes: 0L,
            NonLocalUsageBytes: 0L,
            SharedSystemMemoryBytes: 0L,
            SystemRamOverlapBytes: 0L,
            CapturedUtc: now);
    }

    public GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using (_context.EnterScope())
        {
            if (_disposed)
            {
                return default;
            }
            return _resources.TrimUnusedMemory(level);
        }
    }

    public void TagBufferCategory(GpuBufferHandle buffer, GpuMemoryCategory category)
    {
        if (_disposed || !buffer.IsValid || !GpuMemoryCategoryInfo.IsValid(category))
        {
            return;
        }
        _resources.TagBufferCategory(buffer, category);
    }

    public void TagTextureCategory(GpuTextureHandle texture, GpuMemoryCategory category)
    {
        if (_disposed || !texture.IsValid || !GpuMemoryCategoryInfo.IsValid(category))
        {
            return;
        }
        _resources.TagTextureCategory(texture, category);
    }

    public void RegisterOomEvictionCallback(Func<long, long>? callback)
    {
        _resources.OomEvictionCallback = callback;
    }

    public void PollDeferredDestructions()
    {
        if (_disposed)
        {
            return;
        }
        using (_context.EnterScope())
        {
            if (_disposed)
            {
                return;
            }
            _resources.PollDeferredDestructions();
        }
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

        _resources = new OpenGlResourceTable(_gl);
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
                _glTexImage1D = (delegate* unmanaged<uint, int, int, int, int, uint, uint, void*, void>)_context.GetProcAddress("glTexImage1D");
                _glTexImage3DMultisample = (delegate* unmanaged<uint, int, uint, int, int, int, byte, void>)_context.GetProcAddress("glTexImage3DMultisample");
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
            SupportsIndexBufferOffset: true,
            SupportsEtc2: _caps.SupportsEtc2,
            SupportsAstcLdr: _caps.SupportsAstcLdr);
        _bufferAllocator = new(_gl, _profile, _resources, Capabilities.SupportsAppendBuffer);
        _textureUploader = new(_context, _gl, _caps, _resources);
        _pipelines = new(_gl, _caps, _profile, _resources, Capabilities.SupportsAppendBuffer);
        _readback = new(_gl, _readFbo, _resources, _textureUploader);
        _resources.TrimReadbackCallback = _readback.TrimReadback;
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
        private bool _acquiring;
        private nint _ready, _consumed;
        private uint _texture;
        private bool _disposed;
        internal GpuTextureHandle Target { get; private set; }

        internal bool TryAcquire(int width, int height)
        {
            nint consumed;
            nint ready;
            GpuTextureHandle currentTarget;
            uint currentTexture;

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed || !viewport.IsActive, this);
                if (_published || _acquiring) return false;
                _acquiring = true;
                consumed = _consumed;
                ready = _ready;
                _consumed = 0;
                _ready = 0;
                currentTarget = Target;
                currentTexture = _texture;
            }

            var succeeded = false;
            var targetToDestroy = default(GpuTextureHandle);
            try
            {
                var gl = device._gl;
                if (consumed != 0)
                {
                    gl.WaitSync(consumed, 0, ulong.MaxValue);
                    gl.DeleteSync(consumed);
                }
                if (ready != 0)
                {
                    gl.DeleteSync(ready); // The frame was dropped before the first draw.
                }

                bool reused = false;
                if (currentTarget.IsValid)
                {
                    var desc = device._resources.GetTexture(currentTarget).Desc;
                    if (desc.Width == width && desc.Height == height)
                    {
                        reused = true;
                    }
                    else
                    {
                        device.DestroyTexture(currentTarget);
                        currentTarget = default;
                        currentTexture = 0;
                    }
                }

                if (!reused)
                {
                    currentTarget = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
                        PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                    device.TagTextureCategory(currentTarget, GpuMemoryCategory.SharedResources);
                    currentTexture = device._resources.GetTexture(currentTarget).GlTexture;
                }

                succeeded = true;
            }
            finally
            {
                lock (_sync)
                {
                    if (_disposed || !viewport.IsActive)
                    {
                        Target = default;
                        _texture = 0;
                        if (currentTarget.IsValid)
                        {
                            targetToDestroy = currentTarget;
                        }
                        succeeded = false;
                    }
                    else
                    {
                        Target = currentTarget;
                        _texture = currentTexture;
                    }

                    _acquiring = false;
                }

                if (targetToDestroy.IsValid)
                {
                    device.DestroyTexture(targetToDestroy);
                }
            }

            return succeeded;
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
            try
            {
                gl.Flush();
                return fence;
            }
            catch
            {
                gl.DeleteSync(fence);
                throw;
            }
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
            nint ready;
            nint consumed;
            lock (_sync)
            {
                _disposed = true;
                _published = false;
                ready = _ready;
                consumed = _consumed;
                _ready = _consumed = 0;
            }

            if (ready != 0)
            {
                device._gl.DeleteSync(ready);
            }
            if (consumed != 0)
            {
                try
                {
                    uint status = device._gl.ClientWaitSync(
                        consumed,
                        OpenGlReadback.GL_SYNC_FLUSH_COMMANDS_BIT,
                        5_000_000_000);
                    if (status != OpenGlReadback.GL_ALREADY_SIGNALED && status != OpenGlReadback.GL_CONDITION_SATISFIED)
                    {
                        AssetStudio.Logger.Warning($"OpenGL presentation slot teardown wait ended with status 0x{status:X4}.");
                    }
                }
                finally
                {
                    device._gl.DeleteSync(consumed);
                }
            }
        }

        internal void CloseWithoutContext()
        {
            lock (_sync)
            {
                _disposed = true;
                _published = false;
                _ready = _consumed = 0;
                Target = default;
                _texture = 0;
            }
        }
    }

    internal readonly record struct PresentPacket(PresentSlot Slot, long Generation)
    {
        internal bool Draw(OpenGlOffscreenContext.Viewport? current, Action<int> draw) =>
            Slot.Draw(Generation, current, draw);
        internal void Release() => Slot.Release(Generation);
    }


    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) =>
        _bufferAllocator.CreateBuffer(initialData, kind, mutable, structureStride);

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) =>
        _bufferAllocator.UpdateBuffer(buffer, data);

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false) =>
        _bufferAllocator.MapDynamicBuffer(buffer, noOverwrite);

    public void UnmapDynamicBuffer(GpuBufferHandle buffer) =>
        _bufferAllocator.UnmapDynamicBuffer(buffer);

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) =>
        _bufferAllocator.CreateComputeBuffer(elementCount, elementStride);

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) =>
        _bufferAllocator.CreateAppendBuffer(capacity, elementStride);

    internal bool CanUploadLayerArray(ShaderPreviewTexture map) =>
        _textureUploader.CanUploadLayerArray(map);

    internal GpuTextureHandle UploadLayerArray(IReadOnlyList<ShaderPreviewTexture> layers) =>
        _textureUploader.UploadLayerArray(layers);

    internal GpuTextureHandle CreateLayerView(GpuTextureHandle array, int layer) =>
        _textureUploader.CreateLayerView(array, layer);

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default) =>
        _textureUploader.CreateTexture(desc, initialData, subresources);

    public void GenerateTextureMips(GpuTextureHandle texture) =>
        _textureUploader.GenerateTextureMips(texture);

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) =>
        _textureUploader.UpdateTexture2D(texture, pixels, rowPitch, arraySlice, mipLevel);

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) =>
        _textureUploader.CreateSampler(desc);

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) =>
        _pipelines.CreateGraphicsPipeline(desc);

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) =>
        _pipelines.CreateComputePipeline(desc);

    // Clears & Bindings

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
        var tex = _resources.GetTexture(colorTarget);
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
        try
        {
            ClearDrawFboAttachments();
            AttachColorToDrawFbo(GlDispatchTable.GL_COLOR_ATTACHMENT0, tex, arraySlice, mipLevel);
            uint attachment = GlDispatchTable.GL_COLOR_ATTACHMENT0;
            _gl.DrawBuffers(1, &attachment);

            float* clear = stackalloc float[] { color.X, color.Y, color.Z, color.W };
            _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, clear);
        }
        finally
        {
            ClearDrawFboAttachments();
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        }
        tex.ShadowDepthMirrorDirty = true;
    }

    public void Flush()
    {
        if (!_disposed)
        {
            _resources.SealPendingRetirements(flush: false);
            _gl.Flush();
            _resources.PollDeferredDestructions();
        }
    }

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        var tex = _resources.GetTexture(depthTarget);
        ResetWriteMasksForClear();
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _drawFbo);
        try
        {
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
        }
        finally
        {
            ClearDrawFboAttachments();
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        }
    }

    private void ClearBackgroundTiles(GpuTextureHandle colorTarget, int size)
    {
        var tex = _resources.GetTexture(colorTarget);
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
        try
        {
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
        }
        finally
        {
            _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST);
            ClearDrawFboAttachments();
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        }
    }

    public void ClearComputeOutput(GpuComputeBufferHandle buffer)
    {
        var resource = _resources.GetComputeBuffer(buffer);
        uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
        _gl.BindBuffer(target, resource.GlBuffer);
        try
        {
            long remaining = resource.ByteSize;
            int chunkLen = (int)Math.Min(remaining, ZeroFallbackBufferBytes);
            byte[] zeros = ArrayPool<byte>.Shared.Rent(chunkLen);
            try
            {
                zeros.AsSpan(0, chunkLen).Clear();
                long offset = 0L;
                fixed (byte* ptr = zeros)
                {
                    while (remaining > 0L)
                    {
                        int writeLen = (int)Math.Min(remaining, chunkLen);
                        _gl.BufferSubData(target, (nint)offset, writeLen, ptr);
                        offset += writeLen;
                        remaining -= writeLen;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(zeros);
            }
        }
        finally
        {
            _gl.BindBuffer(target, 0);
        }
    }

    public void ClearComputeOutput(GpuTextureHandle texture)
    {
        var tex = _resources.GetTexture(texture);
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
        try
        {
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
        }
        finally
        {
            ClearDrawFboAttachments();
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        }
    }

    private void ResetWriteMasksForClear()
    {
        _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST);
        _gl.ColorMask(1, 1, 1, 1);
        _gl.DepthMask(1);
        _gl.StencilMaskSeparate(GlDispatchTable.GL_FRONT_AND_BACK, 0xFF);
    }

    // Render Pass, Pipeline State & Resource Binding

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        var pipeline = _resources.GetGraphicsPipeline(pass.Pipeline);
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
            var colorTex = _resources.GetTexture(colorTargets[i]);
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
            AttachDepthToDrawFbo(_resources.GetTexture(pass.DepthTarget));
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
            var append = _resources.GetAppendBuffer(pass.AppendTarget);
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
        _boundVertexStreams[0] = new BoundVertexStream(_resources.GetBuffer(vertexBuffer), vertexStride, 0);
        _boundVertexStreamCount = 1;
        _boundIndexBuffer = _resources.GetBuffer(indexBuffer);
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
            _boundVertexStreams[i] = new BoundVertexStream(s.Buffer.IsValid ? _resources.GetBuffer(s.Buffer) : null, s.Stride, s.Offset);
        }
        _boundVertexStreamCount = streams.Length;
        if (indexBuffer.IsValid)
        {
            _boundIndexBuffer = _resources.GetBuffer(indexBuffer);
            _boundIndexByteOffset = indexByteOffset;
        }
    }

    public void SetTopology(PreviewPrimitiveTopology topology) => _activeTopology = topology;

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        _activeComputePipeline = _resources.GetComputePipeline(pipeline);
        _activeGraphicsPipeline = null;
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            _boundConstantBuffers.Remove((stage, slot));
            return;
        }
        _boundConstantBuffers[(stage, slot)] = new BoundConstantBuffer(buffer, 0, 0);
    }

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset < 0 || byteSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Constant buffer range offset and size must be non-negative.");
        }
        if (!buffer.IsValid)
        {
            _boundConstantBuffers.Remove((stage, slot));
            return;
        }
        _boundConstantBuffers[(stage, slot)] = new BoundConstantBuffer(buffer, byteOffset, byteSize);
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture)
    {
        if (!texture.IsValid)
        {
            _boundTextures.Remove((stage, slot));
            return;
        }
        _boundTextures[(stage, slot)] = texture;
    }

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        if (!sampler.IsValid)
        {
            _boundSamplers.Remove((stage, slot));
            return;
        }
        _boundSamplers[(stage, slot)] = sampler;
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            _boundStructuredBuffers.Remove((stage, slot));
            return;
        }
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromBuffer(buffer);
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            _boundStructuredBuffers.Remove((stage, slot));
            return;
        }
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromComputeBuffer(buffer);
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            _boundStructuredBuffers.Remove((stage, slot));
            return;
        }
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromAppendBuffer(buffer);
    }

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            _boundComputeOutputBuffers.Remove(slot);
            return;
        }
        _boundComputeOutputBuffers[slot] = buffer;
    }

    public void SetComputeOutput(int slot, GpuTextureHandle texture)
    {
        if (!texture.IsValid)
        {
            _boundComputeOutputTextures.Remove(slot);
            return;
        }
        _boundComputeOutputTextures[slot] = texture;
    }

    // Drawing & Compute Dispatch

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
        var append = _resources.GetAppendBuffer(appendBuffer);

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
        var variant = _pipelines.ResolveComputeVariant(pipeline, _boundComputeOutputTextures);
        _gl.UseProgram(variant.Program);
        BindUniformBuffers(variant.Translated.UniformBuffers);
        BindCombinedSamplers(variant.Translated.CombinedSamplers);
        BindStorageBuffers(variant.Translated.StorageBuffers);

        foreach (var img in variant.Translated.Images)
        {
            if (!_boundComputeOutputTextures.TryGetValue(img.DxbcUavSlot, out var texHandle) || !texHandle.IsValid)
            {
                throw new InvalidDataException($"No writable texture bound at compute UAV slot u{img.DxbcUavSlot}.");
            }
            var tex = _resources.GetTexture(texHandle);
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
            if (stage == ShaderPreviewProgramKind.Compute && bound.Handle.IsValid)
            {
                var buf = _resources.GetBuffer(bound.Handle);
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
            if (stage == ShaderPreviewProgramKind.Compute && handle.IsValid)
            {
                inTextures[slot] = ReadTextureForCompute(_resources.GetTexture(handle));
            }
        }

        var samplers = new Dictionary<int, DxbcComputeSamplerState>();
        foreach (var ((stage, slot), handle) in _boundSamplers)
        {
            if (stage == ShaderPreviewProgramKind.Compute && handle.IsValid)
            {
                var s = _resources.GetSampler(handle);
                samplers[slot] = new DxbcComputeSamplerState(s.Desc.FilterMode, s.Desc.WrapMode);
            }
        }

        var inBuffers = new Dictionary<int, DxbcComputeBufferData>();
        foreach (var ((stage, slot), source) in _boundStructuredBuffers)
        {
            if (stage == ShaderPreviewProgramKind.Compute &&
                (source.Buffer.IsValid || source.ComputeBuffer.IsValid || source.AppendBuffer.IsValid))
            {
                inBuffers[slot] = ReadStructuredSourceForCompute(source);
            }
        }

        var outBuffers = new Dictionary<int, DxbcComputeBufferData>();
        foreach (var (slot, handle) in _boundComputeOutputBuffers)
        {
            if (!handle.IsValid) continue;
            var buf = _resources.GetComputeBuffer(handle);
            outBuffers[slot] = new DxbcComputeBufferData(buf.ElementCount, buf.ElementStride, ReadGlBufferBytes(buf.GlBuffer, buf.ByteSize));
        }

        var outTextures = new Dictionary<int, DxbcComputeTextureData>();
        foreach (var (slot, handle) in _boundComputeOutputTextures)
        {
            if (!handle.IsValid) continue;
            outTextures[slot] = ReadTextureForCompute(_resources.GetTexture(handle));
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
            if (!handle.IsValid) continue;
            var buf = _resources.GetComputeBuffer(handle);
            byte[] updated = outBuffers[slot].Data;
            uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
            _gl.BindBuffer(target, buf.GlBuffer);
            fixed (byte* ptr = updated)
            {
                _gl.BufferSubData(target, 0, (nint)Math.Min(buf.ByteSize, updated.LongLength), ptr);
            }
            _gl.BindBuffer(target, 0);
        }

        foreach (var (slot, handle) in _boundComputeOutputTextures)
        {
            if (!handle.IsValid) continue;
            var tex = _resources.GetTexture(handle);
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

    private byte[] ReadGlBufferBytes(uint glBuffer, long byteSize)
    {
        if (byteSize > Array.MaxLength)
        {
            throw new OverflowException($"Buffer readback size {byteSize} exceeds supported array size.");
        }
        var data = new byte[(int)byteSize];
        _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, glBuffer);
        fixed (byte* ptr = data)
        {
            _gl.GetBufferSubData(GlDispatchTable.GL_COPY_READ_BUFFER, 0, (nint)byteSize, ptr);
        }
        _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, 0);
        return data;
    }

    private DxbcComputeBufferData ReadStructuredSourceForCompute(BoundStructuredSource source)
    {
        if (source.ComputeBuffer.IsValid)
        {
            var cb = _resources.GetComputeBuffer(source.ComputeBuffer);
            return new DxbcComputeBufferData(cb.ElementCount, cb.ElementStride, ReadGlBufferBytes(cb.GlBuffer, cb.ByteSize));
        }
        if (source.Buffer.IsValid)
        {
            var b = _resources.GetBuffer(source.Buffer);
            int stride = Math.Max(4, b.StructureStride);
            return new DxbcComputeBufferData(checked((int)(b.ByteSize / stride)), stride, ReadBufferBytes(b));
        }
        var ab = _resources.GetAppendBuffer(source.AppendBuffer);
        return new DxbcComputeBufferData(ab.Capacity, ab.ElementStride, ReadGlBufferBytes(ab.DataBuffer, checked((long)ab.Capacity * ab.ElementStride)));
    }

    private DxbcComputeTextureData ReadTextureForCompute(GlTextureResource tex)
    {
        var imgFmt = MapToDxbcImageFormat(tex.Desc.Format);
        int bpp = PreviewTextureFormatInfo.GetBytesPerBlock(tex.Desc.Format);
        long byteCountLong = checked((long)tex.Desc.Width * tex.Desc.Height * Math.Max(1, tex.Desc.ArraySize) * bpp);
        if (byteCountLong > Array.MaxLength)
        {
            throw new OverflowException($"Texture compute readback size {byteCountLong} exceeds supported array size.");
        }
        var pixels = new byte[(int)byteCountLong];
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
            if (_boundConstantBuffers.TryGetValue((stage, ub.DxbcSlot), out var bound) && bound.Handle.IsValid)
            {
                var buf = _resources.GetBuffer(bound.Handle);
                if (bound.ByteOffset > 0 || bound.ByteSize > 0)
                {
                    long remaining = Math.Max(1L, buf.ByteSize - bound.ByteOffset);
                    long size = bound.ByteSize > 0 ? Math.Min(bound.ByteSize, remaining) : remaining;
                    _gl.BindBufferRange(GlDispatchTable.GL_UNIFORM_BUFFER, (uint)ub.BindingPoint, buf.GlBuffer, bound.ByteOffset, (nint)size);
                }
                else
                {
                    _gl.BindBufferBase(GlDispatchTable.GL_UNIFORM_BUFFER, (uint)ub.BindingPoint, buf.GlBuffer);
                }
            }
            else
            {
                long requestedBytes = Math.Max(16L, (long)ub.Vec4Count * 16L);
                nint size = (nint)Math.Min(requestedBytes, ZeroFallbackBufferBytes);
                _gl.BindBufferRange(GlDispatchTable.GL_UNIFORM_BUFFER, (uint)ub.BindingPoint, EnsureZeroFallbackBuffer(), 0, size);
            }
        }
    }

    private void BindCombinedSamplers(IReadOnlyList<GlslCombinedSamplerBinding> bindings)
    {
        foreach (var cs in bindings)
        {
            if (cs.IsBindless) continue;
            var stage = MapFromDxbcStage(cs.Stage);
            uint expectedTarget = MapSamplerTarget(cs.Dimension, cs.IsMultisampled);
            bool boundFallback = false;
            _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0 + (uint)cs.TextureUnit);
            if (_boundTextures.TryGetValue((stage, cs.TextureSlot), out var texHandle) && texHandle.IsValid)
            {
                var tex = _resources.GetTexture(texHandle);
                if (tex.Target != expectedTarget)
                {
                    uint fallbackTex = EnsureZeroFallbackTexture(expectedTarget, cs.IsShadowComparison, cs.ReturnType);
                    _gl.BindTexture(expectedTarget, fallbackTex);
                    boundFallback = true;
                }
                else if (cs.IsShadowComparison && tex.Desc.Format == PreviewTextureFormat.R32Float && tex.Target == GlDispatchTable.GL_TEXTURE_2D)
                {
                    uint shadowTex = _textureUploader.EnsureShadowDepthMirror(tex);
                    _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, shadowTex);
                }
                else
                {
                    _gl.BindTexture(tex.Target, tex.GlTexture);
                }
            }
            else
            {
                uint fallbackTex = EnsureZeroFallbackTexture(expectedTarget, cs.IsShadowComparison, cs.ReturnType);
                _gl.BindTexture(expectedTarget, fallbackTex);
                boundFallback = true;
            }
            if (!boundFallback && cs.SamplerSlot >= 0 && _boundSamplers.TryGetValue((stage, cs.SamplerSlot), out var samplerHandle) && samplerHandle.IsValid)
            {
                var sampler = _resources.GetSampler(samplerHandle);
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
            if (sb.IsAppendBuffer)
            {
                if (_activeAppendTarget.IsValid)
                {
                    var append = _resources.GetAppendBuffer(_activeAppendTarget);
                    _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.BindingPoint, append.DataBuffer);
                    if (sb.CounterBindingPoint >= 0)
                    {
                        _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.CounterBindingPoint, append.CounterBuffer);
                    }
                }
                else
                {
                    uint sink = EnsureZeroFallbackUavBuffer();
                    _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.BindingPoint, sink);
                    if (sb.CounterBindingPoint >= 0)
                    {
                        _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.CounterBindingPoint, sink);
                    }
                }
                continue;
            }

            if (sb.IsUnorderedAccess && stage == ShaderPreviewProgramKind.Compute)
            {
                if (_boundComputeOutputBuffers.TryGetValue(sb.DxbcSlot, out var uavHandle) && uavHandle.IsValid)
                {
                    var buf = _resources.GetComputeBuffer(uavHandle);
                    _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.BindingPoint, buf.GlBuffer);
                }
                else
                {
                    _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.BindingPoint, EnsureZeroFallbackUavBuffer());
                }
                continue;
            }

            if (_boundStructuredBuffers.TryGetValue((stage, sb.DxbcSlot), out var src) &&
                (src.Buffer.IsValid || src.ComputeBuffer.IsValid || src.AppendBuffer.IsValid))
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
            else if (sb.UsesTextureBuffer)
            {
                _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0 + (uint)sb.TextureUnit);
                _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, EnsureZeroFallbackTbo());
                _gl.BindSampler((uint)sb.TextureUnit, 0);
            }
            else
            {
                _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (uint)sb.BindingPoint, EnsureZeroFallbackBuffer());
            }
        }
    }

    private uint EnsureZeroFallbackBuffer()
    {
        if (_zeroFallbackBuffer != 0)
        {
            return _zeroFallbackBuffer;
        }
        _zeroFallbackBuffer = AllocateZeroBuffer(GlDispatchTable.GL_UNIFORM_BUFFER, GlDispatchTable.GL_STATIC_DRAW, "EnsureZeroFallbackBuffer");
        return _zeroFallbackBuffer;
    }

    private uint EnsureZeroFallbackUavBuffer()
    {
        if (_zeroFallbackUavBuffer != 0)
        {
            return _zeroFallbackUavBuffer;
        }
        _zeroFallbackUavBuffer = AllocateZeroBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, GlDispatchTable.GL_DYNAMIC_COPY, "EnsureZeroFallbackUavBuffer");
        return _zeroFallbackUavBuffer;
    }

    private uint AllocateZeroBuffer(uint target, uint usage, string label)
    {
        return _resources.ExecuteWithOomRecovery(ZeroFallbackBufferBytes, () =>
        {
            uint buffer = _gl.GenBuffer();
            try
            {
                var zeros = new byte[ZeroFallbackBufferBytes];
                _gl.BindBuffer(target, buffer);
                try
                {
                    fixed (byte* ptr = zeros)
                    {
                        _gl.BufferData(target, ZeroFallbackBufferBytes, ptr, usage);
                    }
                }
                finally
                {
                    _gl.BindBuffer(target, 0);
                }
                _gl.CheckError(label, ZeroFallbackBufferBytes);
                return buffer;
            }
            catch
            {
                if (buffer != 0) _gl.DeleteBuffer(buffer);
                throw;
            }
        });
    }

    private uint EnsureZeroFallbackTbo()
    {
        if (_zeroFallbackTbo != 0)
        {
            return _zeroFallbackTbo;
        }
        _zeroFallbackTbo = _bufferAllocator.CreateBufferTexture(EnsureZeroFallbackBuffer());
        return _zeroFallbackTbo;
    }

    private uint EnsureZeroFallbackTexture(uint target, bool isShadowComparison, DxbcReturnType returnType)
    {
        bool isShadow = isShadowComparison && target is
            GL_TEXTURE_1D or
            GlDispatchTable.GL_TEXTURE_2D or
            GlDispatchTable.GL_TEXTURE_CUBE_MAP or
            GL_TEXTURE_1D_ARRAY or
            GlDispatchTable.GL_TEXTURE_2D_ARRAY or
            GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY;
        var returnKind = isShadow ? ZeroFallbackReturnKind.Float : MapFallbackReturnKind(returnType);
        var key = new ZeroFallbackTextureKey(target, isShadow, returnKind);
        if (_zeroFallbackTextures.TryGetValue(key, out var existing))
        {
            return existing.Texture;
        }

        int internalFormat;
        uint pixelFormat;
        uint pixelType;
        if (isShadow)
        {
            internalFormat = (int)GlDispatchTable.GL_DEPTH_COMPONENT32F;
            pixelFormat = GlDispatchTable.GL_DEPTH_COMPONENT;
            pixelType = GlDispatchTable.GL_FLOAT;
        }
        else if (returnKind == ZeroFallbackReturnKind.UInt)
        {
            internalFormat = (int)GL_RGBA8UI;
            pixelFormat = GL_RGBA_INTEGER;
            pixelType = GlDispatchTable.GL_UNSIGNED_BYTE;
        }
        else if (returnKind == ZeroFallbackReturnKind.SInt)
        {
            internalFormat = (int)GL_RGBA8I;
            pixelFormat = GL_RGBA_INTEGER;
            pixelType = GL_BYTE;
        }
        else
        {
            internalFormat = (int)GlDispatchTable.GL_RGBA8;
            pixelFormat = GlDispatchTable.GL_RGBA;
            pixelType = GlDispatchTable.GL_UNSIGNED_BYTE;
        }

        long fallbackTexBytes = target is GlDispatchTable.GL_TEXTURE_CUBE_MAP or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY
            ? 6L * 4L
            : 4L;

        uint texture = _resources.ExecuteWithOomRecovery(fallbackTexBytes, () =>
        {
            uint tex = _gl.GenTexture();
            _gl.BindTexture(target, tex);
            try
            {
                if (target == GlDispatchTable.GL_TEXTURE_2D_MULTISAMPLE)
                {
                    _gl.TexImage2DMultisample(target, 1, (uint)internalFormat, 1, 1, 1);
                }
                else if (target == GL_TEXTURE_2D_MULTISAMPLE_ARRAY)
                {
                    if (_glTexImage3DMultisample == null)
                    {
                        throw new NotSupportedException("OpenGL context does not expose glTexImage3DMultisample for multisample array fallback texture.");
                    }
                    _glTexImage3DMultisample(target, 1, (uint)internalFormat, 1, 1, 1, 1);
                }
                else
                {
                    _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_BASE_LEVEL, 0);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MAX_LEVEL, 0);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_NEAREST);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_NEAREST);
                    _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    if (target != GL_TEXTURE_1D)
                    {
                        _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    }
                    if (target is GlDispatchTable.GL_TEXTURE_3D or GlDispatchTable.GL_TEXTURE_CUBE_MAP or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
                    {
                        _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_WRAP_R, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
                    }
                    if (isShadow)
                    {
                        _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_COMPARE_MODE, (int)GlDispatchTable.GL_COMPARE_REF_TO_TEXTURE);
                        _gl.TexParameteri(target, GlDispatchTable.GL_TEXTURE_COMPARE_FUNC, (int)GlDispatchTable.GL_LEQUAL);
                    }

                    byte* zeroPtr = stackalloc byte[24];
                    new Span<byte>(zeroPtr, 24).Clear();
                    switch (target)
                    {
                        case GL_TEXTURE_1D:
                            if (_glTexImage1D == null)
                            {
                                throw new NotSupportedException("OpenGL context does not expose glTexImage1D for 1D fallback texture.");
                            }
                            _glTexImage1D(GL_TEXTURE_1D, 0, internalFormat, 1, 0, pixelFormat, pixelType, zeroPtr);
                            break;
                        case GlDispatchTable.GL_TEXTURE_2D:
                            _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, internalFormat, 1, 1, 0, pixelFormat, pixelType, zeroPtr);
                            break;
                        case GlDispatchTable.GL_TEXTURE_3D:
                            _gl.TexImage3D(GlDispatchTable.GL_TEXTURE_3D, 0, internalFormat, 1, 1, 1, 0, pixelFormat, pixelType, zeroPtr);
                            break;
                        case GlDispatchTable.GL_TEXTURE_CUBE_MAP:
                            for (uint face = 0; face < 6; face++)
                            {
                                _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + face, 0, internalFormat, 1, 1, 0, pixelFormat, pixelType, zeroPtr);
                            }
                            break;
                        case GL_TEXTURE_1D_ARRAY:
                            _gl.TexImage2D(GL_TEXTURE_1D_ARRAY, 0, internalFormat, 1, 1, 0, pixelFormat, pixelType, zeroPtr);
                            break;
                        case GlDispatchTable.GL_TEXTURE_2D_ARRAY:
                            _gl.TexImage3D(GlDispatchTable.GL_TEXTURE_2D_ARRAY, 0, internalFormat, 1, 1, 1, 0, pixelFormat, pixelType, zeroPtr);
                            break;
                        case GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY:
                            _gl.TexImage3D(GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY, 0, internalFormat, 1, 1, 6, 0, pixelFormat, pixelType, zeroPtr);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(target), $"Unsupported zero fallback texture target 0x{target:X4}.");
                    }
                }

                _gl.CheckError($"EnsureZeroFallbackTexture(0x{target:X4}, shadow={isShadow}, kind={returnKind})", fallbackTexBytes);
                return tex;
            }
            catch
            {
                if (tex != 0) _gl.DeleteTexture(tex);
                throw;
            }
            finally
            {
                _gl.BindTexture(target, 0);
            }
        });

        _zeroFallbackTextures.Add(key, (texture, fallbackTexBytes));
        _zeroFallbackTextureBytes = OpenGlMemoryMath.SaturatingAdd(_zeroFallbackTextureBytes, fallbackTexBytes);
        return texture;
    }

    private static uint MapSamplerTarget(DxbcResourceDimension dimension, bool isMultisampled) => dimension switch
    {
        DxbcResourceDimension.Texture1D => GL_TEXTURE_1D,
        DxbcResourceDimension.Texture2D => isMultisampled ? GlDispatchTable.GL_TEXTURE_2D_MULTISAMPLE : GlDispatchTable.GL_TEXTURE_2D,
        DxbcResourceDimension.Texture2DMultisample => GlDispatchTable.GL_TEXTURE_2D_MULTISAMPLE,
        DxbcResourceDimension.Texture3D => GlDispatchTable.GL_TEXTURE_3D,
        DxbcResourceDimension.TextureCube => GlDispatchTable.GL_TEXTURE_CUBE_MAP,
        DxbcResourceDimension.Texture1DArray => GL_TEXTURE_1D_ARRAY,
        DxbcResourceDimension.Texture2DArray => isMultisampled ? GL_TEXTURE_2D_MULTISAMPLE_ARRAY : GlDispatchTable.GL_TEXTURE_2D_ARRAY,
        DxbcResourceDimension.Texture2DMultisampleArray => GL_TEXTURE_2D_MULTISAMPLE_ARRAY,
        DxbcResourceDimension.TextureCubeArray => GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY,
        _ => GlDispatchTable.GL_TEXTURE_2D
    };

    private static ZeroFallbackReturnKind MapFallbackReturnKind(DxbcReturnType returnType) => returnType switch
    {
        DxbcReturnType.UInt => ZeroFallbackReturnKind.UInt,
        DxbcReturnType.SInt => ZeroFallbackReturnKind.SInt,
        _ => ZeroFallbackReturnKind.Float
    };

    private void ResolveStructuredGlIds(BoundStructuredSource src, out uint glBuffer, out uint tboTexture)
    {
        if (src.Buffer.IsValid)
        {
            var b = _resources.GetBuffer(src.Buffer);
            glBuffer = b.GlBuffer;
            tboTexture = b.TboTexture;
            return;
        }
        if (src.ComputeBuffer.IsValid)
        {
            var cb = _resources.GetComputeBuffer(src.ComputeBuffer);
            glBuffer = cb.GlBuffer;
            tboTexture = cb.TboTexture;
            return;
        }
        var ab = _resources.GetAppendBuffer(src.AppendBuffer);
        glBuffer = ab.DataBuffer;
        tboTexture = 0;
    }

    private uint EnsureTboForSource(BoundStructuredSource src)
    {
        if (src.Buffer.IsValid)
        {
            var b = _resources.GetBuffer(src.Buffer);
            if (b.TboTexture == 0) b.TboTexture = _bufferAllocator.CreateBufferTexture(b.GlBuffer);
            return b.TboTexture;
        }
        if (src.ComputeBuffer.IsValid)
        {
            var cb = _resources.GetComputeBuffer(src.ComputeBuffer);
            if (cb.TboTexture == 0) cb.TboTexture = _bufferAllocator.CreateBufferTexture(cb.GlBuffer);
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

    // Copy, Resolve, Capability Checks & Readback

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = _resources.GetTexture(source);
        var dst = _resources.GetTexture(destination);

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
        bool depth = src.Desc.Format == PreviewTextureFormat.Depth32Float && dst.Desc.Format == src.Desc.Format;
        uint attachment = depth ? GlDispatchTable.GL_DEPTH_ATTACHMENT : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        uint colorBuffer = depth ? GlDispatchTable.GL_NONE : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _blitReadFbo);
        _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, _blitDrawFbo);
        try
        {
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
        }
        finally
        {
            _gl.FramebufferTexture(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, 0, 0);
            _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, 0, 0);
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        }
        dst.ShadowDepthMirrorDirty = true;
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = _resources.GetTexture(source);
        var dst = _resources.GetTexture(destination);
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
        try
        {
            Attach2DOrMsaa(_blitReadFbo, GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, src, sourceMip, sourceSlice);
            Attach2DOrMsaa(_blitDrawFbo, GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, dst, destinationMip, destinationSlice);
            _gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
            _gl.DrawBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
            _gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, GlDispatchTable.GL_COLOR_BUFFER_BIT, GlDispatchTable.GL_NEAREST);
        }
        finally
        {
            _gl.FramebufferTexture(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, 0, 0);
            _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, 0, 0);
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, 0);
        }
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

    internal bool TryQueuePresentationReadback(GpuTextureHandle source, int width, int height) =>
        _readback.TryQueuePresentationReadback(source, width, height);

    internal bool TryCompletePresentationReadbackInto(Span<byte> destination, ulong timeoutNanoseconds = 0) =>
        _readback.TryCompletePresentationReadbackInto(destination, timeoutNanoseconds);

    internal byte[]? TryCompletePresentationReadback(ulong timeoutNanoseconds = 0) =>
        _readback.TryCompletePresentationReadback(timeoutNanoseconds);

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
        _readback.ReadPixels(source, width, height, format);

    internal void CancelPendingPresentationReadback() =>
        _readback.CancelPendingPresentationReadback();

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination) =>
        _readback.ReadPixelsInto(source, width, height, format, destination);

    // Disposal

    public void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        if (_disposed || !handle.IsValid) return;
        using (_context.EnterScope())
        {
            if (_disposed) return;
            if (_activeAppendTarget == handle) _activeAppendTarget = default;
            foreach (var (slot, source) in _boundStructuredBuffers)
                if (source.AppendBuffer == handle) _boundStructuredBuffers.Remove(slot);
            _resources.DestroyAppendBuffer(handle);
        }
    }

    public void DestroyComputeBuffer(GpuComputeBufferHandle handle)
    {
        if (_disposed || !handle.IsValid) return;
        using (_context.EnterScope())
        {
            if (_disposed) return;
            foreach (var (slot, source) in _boundStructuredBuffers)
                if (source.ComputeBuffer == handle) _boundStructuredBuffers.Remove(slot);
            foreach (var (slot, buffer) in _boundComputeOutputBuffers)
                if (buffer == handle) _boundComputeOutputBuffers.Remove(slot);
            _resources.DestroyComputeBuffer(handle);
        }
    }

    public void DestroyBuffer(GpuBufferHandle handle)
    {
        if (_disposed || !handle.IsValid) return;
        using (_context.EnterScope())
        {
            if (_disposed || _resources.DestroyBuffer(handle) is not { } resource) return;
            foreach (var (slot, source) in _boundStructuredBuffers)
                if (source.Buffer == handle) _boundStructuredBuffers.Remove(slot);
            foreach (var (slot, buffer) in _boundConstantBuffers)
                if (buffer.Handle == handle) _boundConstantBuffers.Remove(slot);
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
        }
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        if (_disposed || !handle.IsValid) return;
        using (_context.EnterScope())
        {
            if (_disposed || _resources.DestroyGraphicsPipeline(handle) is not { } pipeline) return;
            if (ReferenceEquals(_activeGraphicsPipeline, pipeline))
            {
                _activeGraphicsPipeline = null;
            }
        }
    }

    public void DestroyComputePipeline(GpuComputePipelineHandle handle)
    {
        if (_disposed || !handle.IsValid) return;
        using (_context.EnterScope())
        {
            if (_disposed || _resources.DestroyComputePipeline(handle) is not { } pipeline) return;
            if (ReferenceEquals(_activeComputePipeline, pipeline))
            {
                _activeComputePipeline = null;
            }
        }
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        if (_disposed || !handle.IsValid) return;
        using (_context.EnterScope())
        {
            if (_disposed) return;
            foreach (var (slot, texture) in _boundTextures)
                if (texture == handle) _boundTextures.Remove(slot);
            foreach (var (slot, texture) in _boundComputeOutputTextures)
                if (texture == handle) _boundComputeOutputTextures.Remove(slot);
            _resources.DestroyTexture(handle);
        }
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        if (_disposed || !handle.IsValid) return;
        using (_context.EnterScope())
        {
            if (_disposed) return;
            foreach (var (slot, sampler) in _boundSamplers)
                if (sampler == handle) _boundSamplers.Remove(slot);
            _resources.DestroySampler(handle);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        IDisposable? scope = null;
        try
        {
            try
            {
                scope = _context.EnterScope();
            }
            catch (Exception ex)
            {
                AssetStudio.Logger.Warning($"OpenGlPreviewDevice.Dispose could not enter OpenGL context scope: {ex.Message}");
            }

            if (scope != null)
            {
                if (_presentSlots != null)
                {
                    foreach (var slot in _presentSlots)
                    {
                        try { slot.Close(); }
                        catch (Exception ex) { AssetStudio.Logger.Warning($"OpenGL presentation slot close failed: {ex.Message}"); }
                    }
                }
                try { _gl.Finish(); }
                catch (Exception ex) { AssetStudio.Logger.Warning($"OpenGL glFinish during dispose failed: {ex.Message}"); }
                try { _gl.UseProgram(0); } catch { }
                try { _gl.BindVertexArray(0); } catch { }
                try { _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0); } catch { }

                try { _readback?.Dispose(); }
                catch (Exception ex) { AssetStudio.Logger.Warning($"OpenGlReadback dispose failed: {ex.Message}"); }
                try { _resources.Dispose(); }
                catch (Exception ex) { AssetStudio.Logger.Warning($"OpenGlResourceTable dispose failed: {ex.Message}"); }
                if (_zeroFallbackTbo != 0) try { _gl.DeleteTexture(_zeroFallbackTbo); } catch { }
                foreach (var fallbackTex in _zeroFallbackTextures.Values)
                {
                    if (fallbackTex.Texture != 0) try { _gl.DeleteTexture(fallbackTex.Texture); } catch { }
                }
                if (_zeroFallbackBuffer != 0) try { _gl.DeleteBuffer(_zeroFallbackBuffer); } catch { }
                if (_zeroFallbackUavBuffer != 0) try { _gl.DeleteBuffer(_zeroFallbackUavBuffer); } catch { }
                if (_emptyVao != 0) try { _gl.DeleteVertexArray(_emptyVao); } catch { }
                if (_drawFbo != 0) try { _gl.DeleteFramebuffer(_drawFbo); } catch { }
                if (_readFbo != 0) try { _gl.DeleteFramebuffer(_readFbo); } catch { }
                if (_blitReadFbo != 0) try { _gl.DeleteFramebuffer(_blitReadFbo); } catch { }
                if (_blitDrawFbo != 0) try { _gl.DeleteFramebuffer(_blitDrawFbo); } catch { }
            }
            else
            {
                if (_presentSlots != null)
                {
                    foreach (var slot in _presentSlots) slot.CloseWithoutContext();
                }
                _resources.ClearWithoutContext();
            }
        }
        finally
        {
            _boundConstantBuffers.Clear();
            _boundTextures.Clear();
            _boundSamplers.Clear();
            _boundStructuredBuffers.Clear();
            _boundComputeOutputBuffers.Clear();
            _boundComputeOutputTextures.Clear();
            _zeroFallbackTbo = 0;
            _zeroFallbackTextures.Clear();
            _zeroFallbackTextureBytes = 0L;
            _zeroFallbackBuffer = 0;
            _zeroFallbackUavBuffer = 0;
            _resources.OomEvictionCallback = null;
            _resources.TrimReadbackCallback = null;
            _activeGraphicsPipeline = null;
            _activeComputePipeline = null;
            _activeAppendTarget = default;
            _boundIndexBuffer = null;
            _boundIndexByteOffset = 0;
            _boundVertexStreamCount = 0;
            Array.Clear(_boundVertexStreams);
            scope?.Dispose();
            _context.Dispose();
        }
    }

    // GL State & Format Mapping Helpers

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

    private enum ZeroFallbackReturnKind : byte
    {
        Float,
        UInt,
        SInt
    }

    private readonly record struct ZeroFallbackTextureKey(
        uint Target,
        bool IsShadowComparison,
        ZeroFallbackReturnKind ReturnKind);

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

}
