using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;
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
    private const uint GL_TEXTURE_IMMUTABLE_FORMAT = 0x912F;
    private const int ZeroFallbackBufferBytes = 65536;

    private readonly OpenGlOffscreenContext _context;
    private readonly GlDispatchTable _gl;
    private readonly OpenGlContextCapabilities _caps;
    private readonly GlslTargetProfile _profile;

    private readonly uint _readFbo;
    private readonly uint _blitReadFbo;
    private readonly uint _blitDrawFbo;
    private readonly uint _emptyVao;
    private readonly OpenGlResourceTable _resources;
    private readonly OpenGlBufferAllocator _bufferAllocator;
    private readonly OpenGlTextureUploader _textureUploader;
    private readonly OpenGlPipelineCompiler _pipelines;
    private readonly IShaderArtifactShareHub _shareHub;
    private readonly OpenGlReadback _readback;
    internal bool HasPendingPresentation => _readback.HasPendingPresentation;
    internal bool IsDisposed => _disposed;
    internal long TrimReadback() => _disposed ? 0L : _readback.TrimReadback();

    private readonly Dictionary<FboCacheKey, uint> _fboCache = new();
    private readonly Dictionary<uint, List<FboCacheKey>> _fboByTexture = new();
    private readonly Dictionary<VaoCacheKey, uint> _vaoCache = new();
    private readonly Dictionary<uint, List<VaoCacheKey>> _vaoByPipeline = new();
    private readonly Dictionary<uint, List<VaoCacheKey>> _vaoByBuffer = new();
    private CpuComputeFallbackScratch? _cpuComputeScratch;
    private GlBindingDirtyFlags _bindingDirty = GlBindingDirtyFlags.All;
    private GlGraphicsPipelineResource? _lastAppliedGraphicsPipeline;
    private GlBufferResource? _lastAppliedIndexBuffer;
    private uint _lastAppliedIndexGlBuffer;
    private bool _lastAppliedVaoIsConstantFree;

    private uint _shadowProgram;
    private uint _shadowDrawFbo;
    private uint _shadowReadFbo;
    private uint _shadowVao;
    private bool _hasShadowViewport;
    private int _shadowVpX, _shadowVpY, _shadowVpW, _shadowVpH;
    private bool _hasShadowScissorTest, _shadowScissorEnabled;
    private bool _hasShadowScissorRect;
    private int _shadowScissorX, _shadowScissorY, _shadowScissorW, _shadowScissorH;
    private bool _hasShadowFramebufferSrgb, _shadowFramebufferSrgb;
    private bool _hasShadowFrontFace;
    private uint _shadowFrontFace;
    private bool _hasShadowCull, _shadowCullEnabled, _hasShadowCullFace;
    private uint _shadowCullFace;
    private bool _hasShadowDepthClamp, _shadowDepthClampEnabled;
    private bool _hasShadowPolyOffset, _shadowPolyOffsetEnabled, _hasShadowPolyOffsetValues;
    private float _shadowPolyOffsetFactor, _shadowPolyOffsetUnits;
    private bool _hasShadowMultisample, _shadowMultisampleEnabled;
    private bool _hasShadowAlphaToCov, _shadowAlphaToCovEnabled;
    private bool _hasShadowDepthTest, _shadowDepthTestEnabled, _hasShadowDepthFunc;
    private uint _shadowDepthFunc;
    private bool _hasShadowDepthMask, _shadowDepthMask;
    private bool _hasShadowStencilTest, _shadowStencilEnabled;
    private bool _hasShadowStencilFrontFunc;
    private uint _shadowStencilFrontFunc, _shadowStencilFrontReadMask;
    private int _shadowStencilFrontRef;
    private bool _hasShadowStencilFrontOp;
    private uint _shadowStencilFrontFail, _shadowStencilFrontDepthFail, _shadowStencilFrontPass;
    private bool _hasShadowStencilBackFunc;
    private uint _shadowStencilBackFunc, _shadowStencilBackReadMask;
    private int _shadowStencilBackRef;
    private bool _hasShadowStencilBackOp;
    private uint _shadowStencilBackFail, _shadowStencilBackDepthFail, _shadowStencilBackPass;
    private bool _hasShadowStencilWriteMask;
    private uint _shadowStencilWriteMask;
    private int _shadowPatchVertices;

    private bool _hasShadowGlobalColorMask, _shadowAllRtsMatchGlobalMask;
    private byte _shadowGlobalColorMask;
    private bool _hasShadowGlobalBlendEnable, _shadowAllRtsMatchGlobalBlendEnable, _shadowGlobalBlendEnabled;
    private bool _hasShadowGlobalBlendFunc, _shadowAllRtsMatchGlobalBlendFunc;
    private uint _shadowGlobalSrcRgb, _shadowGlobalDstRgb, _shadowGlobalSrcA, _shadowGlobalDstA;
    private bool _hasShadowGlobalBlendEq, _shadowAllRtsMatchGlobalBlendEq;
    private uint _shadowGlobalEqRgb, _shadowGlobalEqA;
    private readonly byte[] _shadowRtColorMask = new byte[8];
    private readonly bool[] _shadowRtBlendEnabled = new bool[8];
    private readonly bool[] _shadowRtBlendFuncValid = new bool[8];
    private readonly uint[] _shadowRtSrcRgb = new uint[8];
    private readonly uint[] _shadowRtDstRgb = new uint[8];
    private readonly uint[] _shadowRtSrcA = new uint[8];
    private readonly uint[] _shadowRtDstA = new uint[8];
    private readonly bool[] _shadowRtBlendEqValid = new bool[8];
    private readonly uint[] _shadowRtEqRgb = new uint[8];
    private readonly uint[] _shadowRtEqA = new uint[8];

    private int _shadowActiveUnit = -1;
    private int _textureUnitInvalidationSeq;
    private TextureUnitShadow[] _shadowTextureUnits = Array.Empty<TextureUnitShadow>();
    private IndexedBufferShadow[] _shadowUbos = new IndexedBufferShadow[16];
    private IndexedBufferShadow[] _shadowSsbos = new IndexedBufferShadow[16];

    private readonly delegate* unmanaged<uint, uint, void> _glEnablei;
    private readonly delegate* unmanaged<uint, uint, void> _glDisablei;
    private readonly delegate* unmanaged<uint, byte, byte, byte, byte, void> _glColorMaski;
    private readonly delegate* unmanaged<uint, uint, uint, uint, uint, void> _glBlendFuncSeparatei;
    private readonly delegate* unmanaged<uint, uint, uint, void> _glBlendEquationSeparatei;
    private readonly delegate* unmanaged<uint, int, int, int, int, uint, uint, void*, void> _glTexImage1D;
    private readonly delegate* unmanaged<uint, int, uint, int, int, int, byte, void> _glTexImage3DMultisample;
    private readonly delegate* unmanaged<uint, uint, int*, void> _glGetTexParameteriv;
    private readonly bool _supportsPerTargetBlend;

    private uint _zeroFallbackBuffer;
    private uint _zeroFallbackUavBuffer;
    private uint _zeroFallbackTbo;
    private readonly Dictionary<ZeroFallbackTextureKey, (uint Texture, long Bytes)> _zeroFallbackTextures = new();
    private long _zeroFallbackTextureBytes;

    // Active pipeline & binding state
    private GlGraphicsPipelineResource? _activeGraphicsPipeline;
    private bool _upperLeftClipOrigin;
    private GlComputePipelineResource? _activeComputePipeline;
    private GpuAppendBufferHandle _activeAppendTarget;
    private readonly BoundVertexStream[] _boundVertexStreams = new BoundVertexStream[8];
    private int _boundVertexStreamCount;
    private GlBufferResource? _boundIndexBuffer;
    private int _boundIndexByteOffset;
    private PreviewPrimitiveTopology _activeTopology = PreviewPrimitiveTopology.TriangleList;

    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundConstantBuffer> _boundConstantBuffers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuTextureHandle> _boundTextures = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), int> _boundTextureMips = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuSamplerHandle> _boundSamplers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundStructuredSource> _boundStructuredBuffers = new();
    private readonly Dictionary<int, GpuComputeBufferHandle> _boundComputeOutputBuffers = new();
    private readonly Dictionary<int, GpuTextureHandle> _boundComputeOutputTextures = new();
    private readonly Dictionary<int, int> _boundComputeOutputTextureMips = new();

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
        var breakdown = _resources.CaptureDetailedMemoryMetrics(
            _readback.ReservedBytes,
            zeroBufBytes,
            zeroUavBytes,
            _zeroFallbackTextureBytes);
        long cachedProgramBytes = _pipelines.CachedProgramBytes;
        long unreferencedProgramBytes = cachedProgramBytes - breakdown.PipelineCachesBytes;
        if (unreferencedProgramBytes > 0L)
        {
            breakdown = breakdown.WithCategoryDelta(GpuMemoryCategory.PipelineCaches, unreferencedProgramBytes);
        }
        return breakdown;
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
    private readonly GraphicsRoute _route = GraphicsRouting.Current;
    private bool? _translateSpirv;
    internal bool TranslateSpirv
    {
        get => _translateSpirv ?? (_route.UsesOpenGlSpirvSource || _route.RequestsSource);
        init => _translateSpirv = value;
    }
    bool IShaderPreviewDevice.TranslatesSpirvGraphics => TranslateSpirv && _caps.SupportsGl45;
    bool IShaderPreviewDevice.TranslatesSpirvCompute => (TranslateSpirv || _route.VerifiedComputeProgram != null) && _caps.SupportsGl45 && UsesNativeGlCompute;

    internal bool UsesNativeGlCompute => _profile.SupportsComputeShaders;
    internal GlslTargetProfile TargetProfile => _profile;
    internal OpenGlContextCapabilities ContextCapabilities => _caps;
    internal bool SupportsProgramBinary => _gl.SupportsProgramBinary;
    internal bool UsesProgramBinaryDiskCache => _pipelines.UsesProgramBinaryDiskCache;
    internal long ProgramsCompiled => _pipelines.ProgramsCompiled;
    internal long ProgramCacheHits => _pipelines.ProgramCacheHits;
    internal long ProgramBinaryDiskHits => _pipelines.ProgramBinaryDiskHits;
    internal long ProgramBinaryDiskMisses => _pipelines.ProgramBinaryDiskMisses;
    internal long GlslTranslations => _pipelines.GlslTranslations;
    internal long GlslCacheHits => _pipelines.GlslCacheHits;
    internal long GlslDiskHits => _pipelines.GlslDiskHits;
    internal int CachedGraphicsProgramCount => _pipelines.CachedGraphicsProgramCount;
    internal int CachedComputeProgramCount => _pipelines.CachedComputeProgramCount;

    internal OpenGlPreviewDevice() : this(forceSoftware: null, forceGl41Profile: false, shareHub: null)
    {
    }

    internal OpenGlPreviewDevice(bool? forceSoftware, bool forceGl41Profile = false)
        : this(OpenGlOffscreenContext.Create(forceSoftware), forceGl41Profile, shareHub: null, enableProgramBinaryDiskCache: null)
    {
    }

    internal OpenGlPreviewDevice(bool? forceSoftware, bool forceGl41Profile, IShaderArtifactShareHub? shareHub)
        : this(OpenGlOffscreenContext.Create(forceSoftware), forceGl41Profile, shareHub, enableProgramBinaryDiskCache: null)
    {
    }

    internal OpenGlPreviewDevice(
        bool? forceSoftware,
        bool forceGl41Profile,
        IShaderArtifactShareHub? shareHub,
        bool? enableProgramBinaryDiskCache = null)
        : this(OpenGlOffscreenContext.Create(forceSoftware), forceGl41Profile, shareHub, enableProgramBinaryDiskCache)
    {
    }

    internal OpenGlPreviewDevice(OpenGlOffscreenContext.Viewport viewport)
        : this(viewport, shareHub: null)
    {
    }

    internal OpenGlPreviewDevice(OpenGlOffscreenContext.Viewport viewport, IShaderArtifactShareHub? shareHub)
        : this(viewport, shareHub, enableProgramBinaryDiskCache: null)
    {
    }

    internal OpenGlPreviewDevice(
        OpenGlOffscreenContext.Viewport viewport,
        IShaderArtifactShareHub? shareHub,
        bool? enableProgramBinaryDiskCache = null)
        : this(viewport.CreateShared(), forceGl41Profile: false, shareHub, enableProgramBinaryDiskCache)
    {
        _presentSlots = [new(this, viewport), new(this, viewport)];
        Capabilities = Capabilities with { SupportsZeroCopyPresentation = true };
    }

    private OpenGlPreviewDevice(
        OpenGlOffscreenContext context,
        bool forceGl41Profile,
        IShaderArtifactShareHub? shareHub,
        bool? enableProgramBinaryDiskCache)
    {
        _context = context;
        _gl = _context.Gl;
        _caps = _context.Capabilities;
        _shareHub = shareHub ?? ShaderArtifactShareHub.Default;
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
        int maxColorAttachments;
        int maxTextureSize;
        ShaderContentDigest programBinaryStampDigest;
        bool useProgramBinaryDiskCache = false;
        try
        {
            using (_context.EnterScope())
            {
                maxColorAttachments = _gl.GetInteger(GlDispatchTable.GL_MAX_COLOR_ATTACHMENTS);
                maxTextureSize = _gl.GetInteger(GlDispatchTable.GL_MAX_TEXTURE_SIZE);
                if (maxColorAttachments <= 0 || maxTextureSize <= 0)
                {
                    throw new InvalidOperationException(
                        $"OpenGL reported invalid device limits (GL_MAX_COLOR_ATTACHMENTS={maxColorAttachments}, GL_MAX_TEXTURE_SIZE={maxTextureSize}).");
                }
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
                string glVendor = _gl.GetAnsiString(GlDispatchTable.GL_VENDOR);
                string glRenderer = _gl.GetAnsiString(GlDispatchTable.GL_RENDERER);
                string glVersion = _gl.GetAnsiString(GlDispatchTable.GL_VERSION);
                string glslVersion = _gl.GetAnsiString(GlDispatchTable.GL_SHADING_LANGUAGE_VERSION);
                useProgramBinaryDiskCache = _gl.SupportsProgramBinary &&
                    OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache(glVendor, enableProgramBinaryDiskCache);
                var hardwareFingerprint = new ShaderCacheHardwareFingerprint(
                    VendorId: 0u,
                    DeviceId: 0u,
                    DriverVersion: 0u,
                    DriverInfo: $"{glVendor}|{glVersion}|{glslVersion}",
                    PipelineCacheUuid: string.Empty,
                    DeviceName: glRenderer);
                var capDigest = DxbcProgramCache.ComputeProfileDigest(_profile);
                programBinaryStampDigest = ShaderCacheInvalidationStamp.Create(
                    translatorVersion: DxbcToGlslTranslator.DxbcToGlslTranslatorVersion,
                    backendKind: ShaderCacheBackendKind.OpenGl,
                    configurationFingerprint: ShaderContentDigest.Zero,
                    capabilityFingerprint: capDigest,
                    hardwareFingerprint: hardwareFingerprint.ComputeDigest(),
                    externalToolFingerprint: null,
                    codeFingerprintOverride: _shareHub.CodeFingerprint).ComputeDigest();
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

                _readFbo = _gl.GenFramebuffer();
                _blitReadFbo = _gl.GenFramebuffer();
                _blitDrawFbo = _gl.GenFramebuffer();
                _emptyVao = _gl.GenVertexArray();
                _shadowTextureUnits = new TextureUnitShadow[Math.Max(16, _profile.TextureLimits!.Combined)];

                _glEnablei = (delegate* unmanaged<uint, uint, void>)_context.GetProcAddress("glEnablei");
                _glDisablei = (delegate* unmanaged<uint, uint, void>)_context.GetProcAddress("glDisablei");
                _glColorMaski = (delegate* unmanaged<uint, byte, byte, byte, byte, void>)_context.GetProcAddress("glColorMaski");
                _glBlendFuncSeparatei = (delegate* unmanaged<uint, uint, uint, uint, uint, void>)_context.GetProcAddress("glBlendFuncSeparatei");
                _glBlendEquationSeparatei = (delegate* unmanaged<uint, uint, uint, void>)_context.GetProcAddress("glBlendEquationSeparatei");
                _glTexImage1D = (delegate* unmanaged<uint, int, int, int, int, uint, uint, void*, void>)_context.GetProcAddress("glTexImage1D");
                _glTexImage3DMultisample = (delegate* unmanaged<uint, int, uint, int, int, int, byte, void>)_context.GetProcAddress("glTexImage3DMultisample");
                _glGetTexParameteriv = (delegate* unmanaged<uint, uint, int*, void>)_context.GetProcAddress("glGetTexParameteriv");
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
            MaxColorAttachments: maxColorAttachments,
            SupportsConstantBufferRange: true,
            ConstantBufferOffsetAlignment: uboAlignment,
            SupportsMapNoOverwriteCb: true,
            SupportsInstancedDrawing: true,
            SupportsIndex16: true,
            SupportsIndexBufferOffset: true,
            SupportsEtc2: _caps.SupportsEtc2,
            SupportsAstcLdr: _caps.SupportsAstcLdr,
            MaxTexture2DDimension: maxTextureSize);
        _bufferAllocator = new(_gl, _profile, _resources, Capabilities.SupportsAppendBuffer);
        _textureUploader = new(_context, _gl, _caps, _resources);
        _pipelines = new(_gl, _caps, _profile, _resources, Capabilities.SupportsAppendBuffer, programBinaryStampDigest, useProgramBinaryDiskCache);
        _readback = new(_gl, _readFbo, _resources, _textureUploader);
        _resources.TrimReadbackCallback = _readback.TrimReadback;
        _resources.GlTextureInvalidatedCallback = InvalidateGlTexture;
        _resources.GlBufferInvalidatedCallback = InvalidateGlBuffer;
        _resources.GlSamplerInvalidatedCallback = InvalidateGlSampler;
        _resources.GlVaoInvalidatedCallback = InvalidateGlVao;
        _resources.GlProgramInvalidatedCallback = InvalidateGlProgram;
        _resources.GlActiveTextureInvalidatedCallback = InvalidateActiveTextureUnit;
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
        private int _width, _height;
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
                        _width = width;
                        _height = height;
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
                var packet = new PresentPacket(this, ++_generation);
                Volatile.Write(ref _published, true);
                return packet;
            }
        }

        // The UI can reject expired packets without waiting for a GL draw to leave the
        // slot lock. Draw checks ownership again under the lock before touching the texture.
        internal bool CanPresent(long generation, int width, int height) =>
            viewport.IsActive && Volatile.Read(ref _published) && Volatile.Read(ref _generation) == generation
            && width == _width && height == _height;

        internal byte[] CopyForTransition(long generation, OpenGlOffscreenContext.Viewport? current, int width, int height)
        {
            if (!ReferenceEquals(current, viewport) || !CanPresent(generation, width, height))
                throw new InvalidOperationException("The shared OpenGL frame is no longer available.");
            // The producer queue serializes slot reuse. Read the texture in its own
            // context without holding the slot lock while the GPU completes the copy.
            using var scope = device.EnterContextScope();
            return device.ReadPixels(Target, width, height, PreviewTextureFormat.Rgba8Unorm);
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
        internal bool CanPresent(int width, int height) => Slot != null && Slot.CanPresent(Generation, width, height);
        internal byte[] CopyForTransition(OpenGlOffscreenContext.Viewport? viewport, int width, int height) =>
            Slot.CopyForTransition(Generation, viewport, width, height);
        internal bool Draw(OpenGlOffscreenContext.Viewport? current, Action<int> draw) =>
            Slot.Draw(Generation, current, draw);
        internal void Release() => Slot?.Release(Generation);
    }


    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        if (kind is PreviewBufferKind.Index or PreviewBufferKind.Index16)
        {
            BindVertexArray(0);
        }
        bool mayTouchActiveUnit = kind == PreviewBufferKind.StructuredShaderResource && !_profile.SupportsShaderStorageBuffers;
        try
        {
            return _bufferAllocator.CreateBuffer(initialData, kind, mutable, structureStride);
        }
        finally
        {
            if (mayTouchActiveUnit)
            {
                InvalidateActiveTextureUnit();
            }
        }
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        var resource = _resources.GetBuffer(buffer);
        uint oldGlBuffer = resource.GlBuffer;
        long oldByteSize = resource.ByteSize;
        bool hasTbo = resource.TboTexture != 0;
        if (resource.Kind is PreviewBufferKind.Index or PreviewBufferKind.Index16)
        {
            BindVertexArray(0);
        }
        try
        {
            _bufferAllocator.UpdateBuffer(buffer, data);
        }
        finally
        {
            if (resource.GlBuffer != oldGlBuffer)
            {
                InvalidateGlBuffer(oldGlBuffer);
            }
            if (resource.Kind == PreviewBufferKind.Constant && resource.ByteSize != oldByteSize)
            {
                _bindingDirty |= GlBindingDirtyFlags.Uniforms;
            }
            if (hasTbo || resource.TboTexture != 0)
            {
                InvalidateActiveTextureUnit();
            }
            if (resource.Kind == PreviewBufferKind.Vertex)
            {
                _bindingDirty |= GlBindingDirtyFlags.VertexStreams;
            }
        }
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var resource = _resources.GetBuffer(buffer);
        if (resource.Kind is PreviewBufferKind.Index or PreviewBufferKind.Index16)
        {
            BindVertexArray(0);
        }
        return _bufferAllocator.MapDynamicBuffer(buffer, noOverwrite);
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        var resource = _resources.GetBuffer(buffer);
        if (resource.Kind is PreviewBufferKind.Index or PreviewBufferKind.Index16)
        {
            BindVertexArray(0);
        }
        try
        {
            _bufferAllocator.UnmapDynamicBuffer(buffer);
        }
        finally
        {
            if (resource.Kind == PreviewBufferKind.Vertex)
            {
                _bindingDirty |= GlBindingDirtyFlags.VertexStreams;
            }
        }
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        try
        {
            return _bufferAllocator.CreateComputeBuffer(elementCount, elementStride);
        }
        finally
        {
            if (!_profile.SupportsShaderStorageBuffers)
            {
                InvalidateActiveTextureUnit();
            }
        }
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) =>
        _bufferAllocator.CreateAppendBuffer(capacity, elementStride);

    internal bool CanUploadLayerArray(ShaderPreviewTexture map) =>
        _textureUploader.CanUploadLayerArray(map);

    internal GpuTextureHandle UploadLayerArray(IReadOnlyList<ShaderPreviewTexture> layers)
    {
        try
        {
            return _textureUploader.UploadLayerArray(layers);
        }
        finally
        {
            InvalidateActiveTextureUnit();
        }
    }

    internal GpuTextureHandle CreateLayerView(GpuTextureHandle array, int layer) =>
        _textureUploader.CreateLayerView(array, layer);

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        try
        {
            return _textureUploader.CreateTexture(desc, initialData, subresources);
        }
        finally
        {
            InvalidateActiveTextureUnit();
        }
    }

    public void GenerateTextureMips(GpuTextureHandle texture)
    {
        try
        {
            _textureUploader.GenerateTextureMips(texture);
        }
        finally
        {
            InvalidateActiveTextureUnit();
        }
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        try
        {
            _textureUploader.UpdateTexture2D(texture, pixels, rowPitch, arraySlice, mipLevel);
        }
        finally
        {
            InvalidateActiveTextureUnit();
        }
    }

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) =>
        _textureUploader.CreateSampler(desc);

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        bool legacy = TranslateSpirv && PreviewSpirv.IsModule(desc.NativeVertex?.Bytecode ?? desc.Vertex.Bytecode);
        var request = DevicePipelineRoute.Graphics(_route, BackendKind, desc, legacy);
        string? sourceDigests = null;
        return request.Create(() => BuildGraphics(desc, true, out sourceDigests),
            () => BuildGraphics(desc, false, out _), () => sourceDigests);
    }

    private GpuGraphicsPipelineHandle BuildGraphics(PreviewGraphicsPipelineDesc desc, bool translate, out string? sourceDigests)
    {
        ShaderTiming.Mark("pipeline.begin");
        bool programBindingsInitialized = false;
        try
        {
            OpenGlSourceBindings? bindings = null;
            if (translate)
            {
                if (!_supportsPerTargetBlend && desc.EffectiveColorTargetCount > 1)
                    throw new NotSupportedException("Generated GLSL requires independent color masks for multiple attachments.");
                desc = OpenGlSpirvSource.Prepare(desc, _shareHub, Capabilities, _caps.SupportsGl45, out bindings);
                bindings.Validate(_gl, _profile);
            }
            sourceDigests = bindings?.SourceDigests;
            return _pipelines.CreateGraphicsPipeline(desc, _shareHub, out programBindingsInitialized, bindings);
        }
        finally
        {
            AssetStudio.Shaders.SpirV.ShaderTiming.Mark("pipeline.end");
            if (programBindingsInitialized)
            {
                _shadowProgram = 0;
            }
        }
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        bool legacy = TranslateSpirv && PreviewSpirv.IsModule(desc.NativeCompute?.Bytecode ?? desc.Kernel.Stage.Bytecode);
        string? sourceDigest = null;
        return DevicePipelineRoute.Compute(_route, BackendKind, desc, legacy).Create(
            () => BuildGeneratedCompute(desc, out sourceDigest), () => _pipelines.CreateComputePipeline(desc, _shareHub), () => sourceDigest);
    }

    private GpuComputePipelineHandle BuildGeneratedCompute(PreviewComputePipelineDesc desc, out string sourceDigest)
    {
        if (!_caps.SupportsGl45 || !UsesNativeGlCompute)
            throw new NotSupportedException("Generated compute requires OpenGL 4.5 with compute support.");
        var source = DeviceShaderProgram.Compute(desc, _shareHub, ShaderTarget.Glsl);
        var prepared = desc with { NativeCompute = OpenGlSpirvSource.Encode(source, _shareHub) };
        var bindings = new OpenGlSourceBindings([source]);
        sourceDigest = bindings.SourceDigests;
        bindings.Validate(_gl, _profile);
        var handle = _pipelines.CreateComputePipeline(prepared, _shareHub, bindings);
        bool initialized = false;
        try
        {
            // Generated GLSL declares image formats. Compile before dispatch so a rejected
            // program can never cause a second submission with the same output bindings.
            _pipelines.ResolveComputeVariant(_resources.GetComputePipeline(handle), new(), _shareHub, out initialized);
            return handle;
        }
        catch
        {
            DestroyComputePipeline(handle);
            throw;
        }
        finally
        {
            if (initialized) _shadowProgram = 0;
        }
    }

    public void ClearBindings()
    {
        _boundConstantBuffers.Clear();
        _boundTextures.Clear();
        _boundTextureMips.Clear();
        _boundSamplers.Clear();
        _boundStructuredBuffers.Clear();
        _boundComputeOutputBuffers.Clear();
        _boundComputeOutputTextures.Clear();
        _boundComputeOutputTextureMips.Clear();
        _activeAppendTarget = default;
        Array.Clear(_boundVertexStreams);
        _boundVertexStreamCount = 0;
        _boundIndexBuffer = null;
        _boundIndexByteOffset = 0;
        _bindingDirty = GlBindingDirtyFlags.All;
        _lastAppliedGraphicsPipeline = null;
        _lastAppliedIndexBuffer = null;
        _lastAppliedIndexGlBuffer = 0;
        _lastAppliedVaoIsConstantFree = false;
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
        SetFramebufferSrgb(tex.Desc.Srgb);
        var key = FboCacheKey.CreateColorOnly(tex, arraySlice, mipLevel);
        BindDrawFramebuffer(GetOrCreateDrawFbo(in key));
        float* clear = stackalloc float[] { color.X, color.Y, color.Z, color.W };
        _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, clear);
        MarkShadowDepthMirrorDirty(tex);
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

    private static bool IsDepthStencilTexture(GlTextureResource tex) =>
        tex.Desc.Format == PreviewTextureFormat.Depth24Stencil8
        || (tex.Desc.Format == PreviewTextureFormat.Depth32Float && tex.Desc.IncludeStencil);

    private static bool IsDepthTexture(GlTextureResource tex) =>
        PreviewTextureFormatInfo.IsDepthFormat(tex.Desc.Format);

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        var tex = _resources.GetTexture(depthTarget);
        ResetWriteMasksForClear();
        var key = FboCacheKey.CreateDepthOnly(tex);
        BindDrawFramebuffer(GetOrCreateDrawFbo(in key));
        if (clearStencil && IsDepthStencilTexture(tex))
        {
            _gl.ClearBufferfi(GlDispatchTable.GL_DEPTH_STENCIL, 0, value, 0);
        }
        else
        {
            _gl.ClearBufferfv(GlDispatchTable.GL_DEPTH, 0, &value);
        }
    }

    private void ClearBackgroundTiles(GpuTextureHandle colorTarget, int size)
    {
        var tex = _resources.GetTexture(colorTarget);
        ResetWriteMasksForClear();
        SetFramebufferSrgb(tex.Desc.Srgb);
        var key = FboCacheKey.CreateColorOnly(tex, arraySlice: -1, mipLevel: 0);
        BindDrawFramebuffer(GetOrCreateDrawFbo(in key));
        SetScissorTest(true);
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
                SetScissorRect(left, top, right - left, bottom - top);
                _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, tileColor);
            }
        }
        SetScissorTest(false);
    }

    public void ClearComputeOutput(GpuComputeBufferHandle buffer)
    {
        var resource = _resources.GetComputeBuffer(buffer);
        uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
        _gl.BindBuffer(target, resource.GlBuffer);
        if (_profile.GlslVersion >= 430 && _gl.ClearBufferData != null)
        {
            byte zero = 0;
            _gl.ClearBufferData(target, GlDispatchTable.GL_R8UI, GlDispatchTable.GL_RED_INTEGER, GlDispatchTable.GL_UNSIGNED_BYTE, &zero);
            return;
        }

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

    public void ClearComputeOutput(GpuTextureHandle texture)
    {
        var tex = _resources.GetTexture(texture);
        MarkShadowDepthMirrorDirty(tex);
        if (_profile.GlslVersion >= 430 && _caps.SupportsClearTexture && _gl.ClearTexImage != null)
        {
            uint* zeros = stackalloc uint[] { 0, 0, 0, 0 };
            for (int mip = 0; mip < tex.Desc.MipLevels; mip++)
            {
                _gl.ClearTexImage(tex.GlTexture, mip, tex.Format.PixelFormat, tex.Format.PixelType, zeros);
            }
            return;
        }

        ResetWriteMasksForClear();
        float* zeroColor = stackalloc float[] { 0f, 0f, 0f, 0f };
        for (int mip = 0; mip < tex.Desc.MipLevels; mip++)
        {
            if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
            {
                for (int slice = 0; slice < tex.Desc.ArraySize; slice++)
                {
                    var key = FboCacheKey.CreateColorOnly(tex, slice, mip);
                    BindDrawFramebuffer(GetOrCreateDrawFbo(in key));
                    _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, zeroColor);
                }
            }
            else if (tex.Target == GlDispatchTable.GL_TEXTURE_3D)
            {
                int mipDepth = Math.Max(1, tex.Desc.Depth >> mip);
                for (int z = 0; z < mipDepth; z++)
                {
                    var key = FboCacheKey.CreateColorOnly(tex, z, mip);
                    BindDrawFramebuffer(GetOrCreateDrawFbo(in key));
                    _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, zeroColor);
                }
            }
            else if (tex.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
            {
                for (int face = 0; face < 6; face++)
                {
                    var key = FboCacheKey.CreateColorOnly(tex, face, mip);
                    BindDrawFramebuffer(GetOrCreateDrawFbo(in key));
                    _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, zeroColor);
                }
            }
            else
            {
                var key = FboCacheKey.CreateColorOnly(tex, arraySlice: -1, mip);
                BindDrawFramebuffer(GetOrCreateDrawFbo(in key));
                _gl.ClearBufferfv(GlDispatchTable.GL_COLOR, 0, zeroColor);
            }
        }
    }

    private void ResetWriteMasksForClear()
    {
        SetScissorTest(false);
        SetGlobalColorMask(0xF);
        SetDepthMask(true);
        SetStencilWriteMask(0xFF);
    }

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        var pipeline = _resources.GetGraphicsPipeline(pass.Pipeline);
        // Converted Direct3D modules retain D3D clip coordinates. The original
        // DXBC/GL path already flips Y in the vertex shader. Native Vulkan
        // modules use the existing positive-height convention.
        bool upperLeft = pipeline.Direct3DClipCoordinates;
        if (upperLeft != _upperLeftClipOrigin)
        {
            _gl.ClipControl(upperLeft ? GlDispatchTable.GL_UPPER_LEFT : GlDispatchTable.GL_LOWER_LEFT,
                GlDispatchTable.GL_ZERO_TO_ONE);
            _upperLeftClipOrigin = upperLeft;
        }
        if (!ReferenceEquals(_activeGraphicsPipeline, pipeline))
        {
            _bindingDirty |= GlBindingDirtyFlags.Pipeline | GlBindingDirtyFlags.Uniforms | GlBindingDirtyFlags.Samplers | GlBindingDirtyFlags.Storage | GlBindingDirtyFlags.VertexStreams;
        }
        if (pass.AppendTarget != _activeAppendTarget)
        {
            _bindingDirty |= GlBindingDirtyFlags.Storage;
        }
        _activeGraphicsPipeline = pipeline;
        _activeComputePipeline = null;
        _activeAppendTarget = pass.AppendTarget;

        Span<GpuTextureHandle> colorTargets = stackalloc GpuTextureHandle[8];
        int drawBufCount = pass.CopyColorTargets(colorTargets);
        var keyBuilder = new FboCacheKeyBuilder();
        bool hasSrgbColorTarget = false;
        for (int i = 0; i < drawBufCount; i++)
        {
            var colorTex = _resources.GetTexture(colorTargets[i]);
            int arraySlice = i == 0 ? pass.RenderTargetArraySlice : -1;
            int mipSlice = i == 0 ? pass.RenderTargetMipSlice : 0;
            keyBuilder.SetColor(i, colorTex, arraySlice, mipSlice);
            MarkShadowDepthMirrorDirty(colorTex);
            hasSrgbColorTarget |= colorTex.Desc.Srgb;
        }
        if (pass.DepthTarget.IsValid)
        {
            keyBuilder.SetDepth(_resources.GetTexture(pass.DepthTarget));
        }

        FboCacheKey fboKey = keyBuilder.Build();
        BindDrawFramebuffer(GetOrCreateDrawFbo(in fboKey));
        // OpenGL applies GL_FRAMEBUFFER_SRGB strictly to attachments whose internal format is GL_SRGB*
        // (GL_RGBA8 / GL_RGBA16F attachments remain linear on mixed MRTs such as DBuffer).
        SetFramebufferSrgb(hasSrgbColorTarget);
        SetScissorTest(false);
        SetViewport(pass.ViewportX, pass.ViewportY, pass.ViewportWidth, pass.ViewportHeight);
        ApplyGraphicsState(pipeline.Desc.State, pipeline.Desc.ColorTargetBlends,
            pipeline.Desc.Multisampled || pipeline.Desc.DepthBlitSamples > 1,
            hasColorTargets: drawBufCount > 0 && !pipeline.Desc.DepthOnly,
            pass.StencilReference,
            pipeline.Desc.FrontCounterClockwise);

        if (pass.AppendTarget.IsValid)
        {
            var append = _resources.GetAppendBuffer(pass.AppendTarget);
            uint zero = 0;
            _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, append.CounterBuffer);
            _gl.BufferSubData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, 0, sizeof(uint), &zero);
        }

        UseProgram(pipeline.EffectiveProgram);
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
        SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset: 0);

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        var vb = _resources.GetBuffer(vertexBuffer);
        var ib = _resources.GetBuffer(indexBuffer);
        if (_boundVertexStreamCount != 1 ||
            !ReferenceEquals(_boundVertexStreams[0].Buffer, vb) ||
            _boundVertexStreams[0].Stride != vertexStride ||
            _boundVertexStreams[0].Offset != 0 ||
            !ReferenceEquals(_boundIndexBuffer, ib))
        {
            _bindingDirty |= GlBindingDirtyFlags.VertexStreams;
        }
        _boundVertexStreams[0] = new BoundVertexStream(vb, vertexStride, 0);
        _boundVertexStreamCount = 1;
        _boundIndexBuffer = ib;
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
        bool changed = _boundVertexStreamCount != streams.Length;
        for (int i = 0; i < streams.Length; i++)
        {
            var s = streams[i];
            var buf = s.Buffer.IsValid ? _resources.GetBuffer(s.Buffer) : null;
            if (!changed &&
                (!ReferenceEquals(_boundVertexStreams[i].Buffer, buf) ||
                 _boundVertexStreams[i].Stride != s.Stride ||
                 _boundVertexStreams[i].Offset != s.Offset))
            {
                changed = true;
            }
            _boundVertexStreams[i] = new BoundVertexStream(buf, s.Stride, s.Offset);
        }
        _boundVertexStreamCount = streams.Length;
        if (indexBuffer.IsValid)
        {
            var ib = _resources.GetBuffer(indexBuffer);
            if (!ReferenceEquals(_boundIndexBuffer, ib))
            {
                changed = true;
            }
            _boundIndexBuffer = ib;
            _boundIndexByteOffset = indexByteOffset;
        }
        if (changed)
        {
            _bindingDirty |= GlBindingDirtyFlags.VertexStreams;
        }
    }

    public void SetTopology(PreviewPrimitiveTopology topology) => _activeTopology = topology;

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        _activeComputePipeline = _resources.GetComputePipeline(pipeline);
        _activeGraphicsPipeline = null;
        _bindingDirty = GlBindingDirtyFlags.All;
        _lastAppliedGraphicsPipeline = null;
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            if (_boundConstantBuffers.Remove((stage, slot)))
            {
                _bindingDirty |= GlBindingDirtyFlags.Uniforms;
            }
            return;
        }
        var next = new BoundConstantBuffer(buffer, 0, 0);
        if (!_boundConstantBuffers.TryGetValue((stage, slot), out var prev) || prev != next)
        {
            _boundConstantBuffers[(stage, slot)] = next;
            _bindingDirty |= GlBindingDirtyFlags.Uniforms;
        }
    }

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset < 0 || byteSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Constant buffer range offset and size must be non-negative.");
        }
        if (!buffer.IsValid)
        {
            if (_boundConstantBuffers.Remove((stage, slot)))
            {
                _bindingDirty |= GlBindingDirtyFlags.Uniforms;
            }
            return;
        }
        var next = new BoundConstantBuffer(buffer, byteOffset, byteSize);
        if (!_boundConstantBuffers.TryGetValue((stage, slot), out var prev) || prev != next)
        {
            _boundConstantBuffers[(stage, slot)] = next;
            _bindingDirty |= GlBindingDirtyFlags.Uniforms;
        }
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture)
    {
        if (!texture.IsValid)
        {
            bool removedMip = _boundTextureMips.Remove((stage, slot));
            if (_boundTextures.Remove((stage, slot)) || removedMip)
            {
                _bindingDirty |= GlBindingDirtyFlags.Samplers;
            }
            return;
        }
        bool clearedMip = _boundTextureMips.Remove((stage, slot));
        if (!_boundTextures.TryGetValue((stage, slot), out var prev) || prev != texture || clearedMip)
        {
            _boundTextures[(stage, slot)] = texture;
            _bindingDirty |= GlBindingDirtyFlags.Samplers;
        }
    }

    public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel)
    {
        if (!texture.IsValid)
        {
            SetTexture(stage, slot, texture);
            return;
        }
        if (mipLevel < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel, "Mip level must be non-negative.");
        }
        bool texChanged = !_boundTextures.TryGetValue((stage, slot), out var prevTex) || prevTex != texture;
        bool mipChanged = !_boundTextureMips.TryGetValue((stage, slot), out int prevMip) || prevMip != mipLevel;
        if (texChanged || mipChanged)
        {
            _boundTextures[(stage, slot)] = texture;
            _boundTextureMips[(stage, slot)] = mipLevel;
            _bindingDirty |= GlBindingDirtyFlags.Samplers;
        }
    }

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        if (!sampler.IsValid)
        {
            if (_boundSamplers.Remove((stage, slot)))
            {
                _bindingDirty |= GlBindingDirtyFlags.Samplers;
            }
            return;
        }
        if (!_boundSamplers.TryGetValue((stage, slot), out var prev) || prev != sampler)
        {
            _boundSamplers[(stage, slot)] = sampler;
            _bindingDirty |= GlBindingDirtyFlags.Samplers;
        }
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            if (_boundStructuredBuffers.Remove((stage, slot)))
            {
                _bindingDirty |= GlBindingDirtyFlags.Storage;
            }
            return;
        }
        var next = BoundStructuredSource.FromBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue((stage, slot), out var prev) || prev != next)
        {
            _boundStructuredBuffers[(stage, slot)] = next;
            _bindingDirty |= GlBindingDirtyFlags.Storage;
        }
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            if (_boundStructuredBuffers.Remove((stage, slot)))
            {
                _bindingDirty |= GlBindingDirtyFlags.Storage;
            }
            return;
        }
        var next = BoundStructuredSource.FromComputeBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue((stage, slot), out var prev) || prev != next)
        {
            _boundStructuredBuffers[(stage, slot)] = next;
            _bindingDirty |= GlBindingDirtyFlags.Storage;
        }
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            if (_boundStructuredBuffers.Remove((stage, slot)))
            {
                _bindingDirty |= GlBindingDirtyFlags.Storage;
            }
            return;
        }
        var next = BoundStructuredSource.FromAppendBuffer(buffer);
        if (!_boundStructuredBuffers.TryGetValue((stage, slot), out var prev) || prev != next)
        {
            _boundStructuredBuffers[(stage, slot)] = next;
            _bindingDirty |= GlBindingDirtyFlags.Storage;
        }
    }

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            if (_boundComputeOutputBuffers.Remove(slot))
            {
                _bindingDirty |= GlBindingDirtyFlags.Storage;
            }
            return;
        }
        if (!_boundComputeOutputBuffers.TryGetValue(slot, out var prev) || prev != buffer)
        {
            _boundComputeOutputBuffers[slot] = buffer;
            _bindingDirty |= GlBindingDirtyFlags.Storage;
        }
    }

    public void SetComputeOutput(int slot, GpuTextureHandle texture)
    {
        if (!texture.IsValid)
        {
            bool removedMip = _boundComputeOutputTextureMips.Remove(slot);
            if (_boundComputeOutputTextures.Remove(slot) || removedMip)
            {
                _bindingDirty |= GlBindingDirtyFlags.Storage;
            }
            return;
        }
        bool clearedMip = _boundComputeOutputTextureMips.Remove(slot);
        if (!_boundComputeOutputTextures.TryGetValue(slot, out var prev) || prev != texture || clearedMip)
        {
            _boundComputeOutputTextures[slot] = texture;
            _bindingDirty |= GlBindingDirtyFlags.Storage;
        }
    }

    public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel)
    {
        if (!texture.IsValid)
        {
            SetComputeOutput(slot, texture);
            return;
        }
        if (mipLevel < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel, "Mip level must be non-negative.");
        }
        bool texChanged = !_boundComputeOutputTextures.TryGetValue(slot, out var prevTex) || prevTex != texture;
        bool mipChanged = !_boundComputeOutputTextureMips.TryGetValue(slot, out int prevMip) || prevMip != mipLevel;
        if (texChanged || mipChanged)
        {
            _boundComputeOutputTextures[slot] = texture;
            _boundComputeOutputTextureMips[slot] = mipLevel;
            _bindingDirty |= GlBindingDirtyFlags.Storage;
        }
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
        if (_activeAppendTarget.IsValid && _gl.MemoryBarrier != null)
        {
            _gl.MemoryBarrier(GlDispatchTable.GL_SHADER_STORAGE_BARRIER_BIT | GlDispatchTable.GL_ATOMIC_COUNTER_BARRIER_BIT);
        }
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

        int drawCount = (int)Math.Min(count, (uint)append.Capacity);
        if (drawCount <= 0)
        {
            return;
        }

        ApplyGraphicsBindings(pipeline);
        _lastAppliedVaoIsConstantFree = false;
        _bindingDirty |= GlBindingDirtyFlags.VertexStreams;
        BindVertexArray(_emptyVao);
        _gl.DrawArrays(GlDispatchTable.GL_POINTS, 0, drawCount);
    }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ)
    {
        var pipeline = _activeComputePipeline ?? throw new InvalidOperationException("No active compute pipeline for Dispatch.");

        if (_profile.SupportsComputeShaders && _gl.DispatchCompute != null && _gl.BindImageTexture != null)
        {
            DispatchNativeGlCompute(pipeline, groupsX, groupsY, groupsZ);
        }
        else if (pipeline.IsNativeGlsl)
        {
            throw new NotSupportedException("Native GLSL compute shaders require OpenGL 4.3+ compute shader support.");
        }
        else
        {
            DispatchCpuComputeFallback(pipeline, groupsX, groupsY, groupsZ);
        }
    }

    private void DispatchNativeGlCompute(GlComputePipelineResource pipeline, uint groupsX, uint groupsY, uint groupsZ)
    {
        bool programBindingsInitialized = false;
        GlCompiledComputeVariant variant;
        try
        {
            variant = _pipelines.ResolveComputeVariant(pipeline, _boundComputeOutputTextures, _shareHub, out programBindingsInitialized);
        }
        finally
        {
            if (programBindingsInitialized)
            {
                _shadowProgram = 0;
            }
        }
        _bindingDirty = GlBindingDirtyFlags.All;
        _lastAppliedGraphicsPipeline = null;
        UseProgram(variant.EffectiveProgram);
        bool generated = pipeline.Generated != null;
        BindUniformBuffers(variant.Translated.UniformBuffers, generated);
        BindCombinedSamplers(variant.Translated.CombinedSamplers, generated);
        BindStorageBuffers(variant.Translated.StorageBuffers, generated);

        foreach (var img in variant.Translated.Images)
        {
            if (!_boundComputeOutputTextures.TryGetValue(img.DxbcUavSlot, out var texHandle) || !texHandle.IsValid)
            {
                throw new InvalidDataException($"No writable texture bound at compute UAV slot u{img.DxbcUavSlot}.");
            }
            var tex = _resources.GetTexture(texHandle);
            MarkShadowDepthMirrorDirty(tex);
            byte layered = tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY
                or GlDispatchTable.GL_TEXTURE_3D
                or GlDispatchTable.GL_TEXTURE_CUBE_MAP
                or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY
                ? (byte)1
                : (byte)0;
            uint access = img.IsReadWrite ? GlDispatchTable.GL_READ_WRITE : GlDispatchTable.GL_WRITE_ONLY;
            int mipLevel = _boundComputeOutputTextureMips.TryGetValue(img.DxbcUavSlot, out int boundMip) ? boundMip : 0;
            if (mipLevel < 0 || mipLevel >= Math.Max(1, tex.Desc.MipLevels))
            {
                throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                    $"Compute UAV mip level {mipLevel} is outside texture mip range [0, {Math.Max(1, tex.Desc.MipLevels) - 1}].");
            }
            _gl.BindImageTexture((uint)img.ImageUnit, tex.GlTexture, mipLevel, layered, 0, access,
                MapImageInternalFormat(img.Format, img.ReturnType, img.ExplicitGlslFormat));
        }

        _gl.DispatchCompute(groupsX, groupsY, groupsZ);
        if (_gl.MemoryBarrier != null)
        {
            uint barriers = 0u;
            if (variant.Translated.Images.Count > 0)
            {
                barriers |= GlDispatchTable.GL_SHADER_IMAGE_ACCESS_BARRIER_BIT
                    | GlDispatchTable.GL_TEXTURE_FETCH_BARRIER_BIT
                    | GlDispatchTable.GL_TEXTURE_UPDATE_BARRIER_BIT
                    | GlDispatchTable.GL_FRAMEBUFFER_BARRIER_BIT;
            }
            bool hasWritableStorage = false;
            bool hasAppend = false;
            var storageBuffers = variant.Translated.StorageBuffers;
            for (int i = 0; i < storageBuffers.Count; i++)
            {
                var sb = storageBuffers[i];
                if (sb.IsUnorderedAccess)
                {
                    hasWritableStorage = true;
                }
                if (sb.IsAppendBuffer)
                {
                    hasWritableStorage = true;
                    hasAppend = true;
                }
            }
            if (hasWritableStorage)
            {
                barriers |= GlDispatchTable.GL_SHADER_STORAGE_BARRIER_BIT
                    | GlDispatchTable.GL_BUFFER_UPDATE_BARRIER_BIT
                    | GlDispatchTable.GL_COMMAND_BARRIER_BIT
                    | GlDispatchTable.GL_VERTEX_ATTRIB_ARRAY_BARRIER_BIT
                    | GlDispatchTable.GL_ELEMENT_ARRAY_BARRIER_BIT
                    | GlDispatchTable.GL_UNIFORM_BARRIER_BIT
                    | GlDispatchTable.GL_TEXTURE_FETCH_BARRIER_BIT;
                if (hasAppend)
                {
                    barriers |= GlDispatchTable.GL_ATOMIC_COUNTER_BARRIER_BIT;
                }
            }
            if (barriers != 0u)
            {
                _gl.MemoryBarrier(barriers);
            }
        }
        _gl.CheckError("DispatchNativeGlCompute");
    }

    private void DispatchCpuComputeFallback(GlComputePipelineResource pipeline, uint groupsX, uint groupsY, uint groupsZ)
    {
        var scratch = _cpuComputeScratch ??= new CpuComputeFallbackScratch();
        var program = pipeline.ParsedProgram ?? throw new InvalidOperationException("CPU compute fallback requires DXBC bytecode.");
        try
        {
            var cbDecls = program.ConstantBuffers;
            for (int i = 0; i < cbDecls.Count; i++)
            {
                int slot = cbDecls[i].Slot;
                if (!_boundConstantBuffers.TryGetValue((ShaderPreviewProgramKind.Compute, slot), out var bound) || !bound.Handle.IsValid)
                {
                    continue;
                }
                var buf = _resources.GetBuffer(bound.Handle);
                if (bound.ByteOffset > 0 || bound.ByteSize > 0)
                {
                    int len = bound.ByteSize > 0
                        ? (int)Math.Min(bound.ByteSize, Math.Max(0L, buf.ByteSize - bound.ByteOffset))
                        : (int)Math.Max(0L, buf.ByteSize - bound.ByteOffset);
                    byte[] dst = scratch.GetOrResizeBuffer(scratch.CbSlices, slot, len);
                    ReadBufferRangeInto(buf, bound.ByteOffset, dst);
                    scratch.ConstantBuffers[slot] = dst;
                }
                else
                {
                    scratch.ConstantBuffers[slot] = ReadBufferBytesForCompute(buf, scratch.CbSlices, slot);
                }
            }

            var resDecls = program.Resources;
            for (int i = 0; i < resDecls.Count; i++)
            {
                var decl = resDecls[i];
                int slot = decl.Slot;
                if (IsBufferDimension(decl.Dimension))
                {
                    if (_boundStructuredBuffers.TryGetValue((ShaderPreviewProgramKind.Compute, slot), out var source) &&
                        (source.Buffer.IsValid || source.ComputeBuffer.IsValid || source.AppendBuffer.IsValid))
                    {
                        scratch.InputBuffers[slot] = ReadStructuredSourceForCompute(source, scratch.InBufferData, slot);
                    }
                }
                else if (_boundTextures.TryGetValue((ShaderPreviewProgramKind.Compute, slot), out var handle) && handle.IsValid)
                {
                    scratch.InputTextures[slot] = ReadTextureForCompute(_resources.GetTexture(handle), scratch.InTexturePixels, slot);
                }
            }

            var samplerDecls = program.Samplers;
            for (int i = 0; i < samplerDecls.Count; i++)
            {
                int slot = samplerDecls[i].Slot;
                if (_boundSamplers.TryGetValue((ShaderPreviewProgramKind.Compute, slot), out var handle) && handle.IsValid)
                {
                    var s = _resources.GetSampler(handle);
                    scratch.Samplers[slot] = new DxbcComputeSamplerState(s.Desc.FilterMode, s.Desc.WrapMode);
                }
            }

            var uavDecls = program.UnorderedAccessViews;
            for (int i = 0; i < uavDecls.Count; i++)
            {
                var decl = uavDecls[i];
                int slot = decl.Slot;
                if (IsBufferDimension(decl.Dimension))
                {
                    if (!_boundComputeOutputBuffers.TryGetValue(slot, out var handle) || !handle.IsValid)
                    {
                        continue;
                    }
                    var buf = _resources.GetComputeBuffer(handle);
                    int byteSize = CheckArrayByteSize(buf.ByteSize, "Buffer readback size");
                    byte[] data = scratch.GetOrResizeBuffer(scratch.OutBufferData, slot, byteSize);
                    ReadGlBufferInto(buf.GlBuffer, data);
                    byte[] snapshot = scratch.GetOrResizeBuffer(scratch.OutBufferSnapshots, slot, byteSize);
                    Buffer.BlockCopy(data, 0, snapshot, 0, byteSize);
                    scratch.OutputBuffers[slot] = new DxbcComputeBufferData(buf.ElementCount, buf.ElementStride, data);
                }
                else
                {
                    if (!_boundComputeOutputTextures.TryGetValue(slot, out var handle) || !handle.IsValid)
                    {
                        continue;
                    }
                    var tex = _resources.GetTexture(handle);
                    var texData = ReadTextureForCompute(tex, scratch.OutTexturePixels, slot);
                    byte[] snapshot = scratch.GetOrResizeBuffer(scratch.OutTextureSnapshots, slot, texData.Pixels.Length);
                    Buffer.BlockCopy(texData.Pixels, 0, snapshot, 0, texData.Pixels.Length);
                    scratch.OutputTextures[slot] = texData;
                }
            }

            DxbcComputeInterpreter.Execute(program, groupsX, groupsY, groupsZ, scratch.Bindings);

            for (int i = 0; i < uavDecls.Count; i++)
            {
                var decl = uavDecls[i];
                int slot = decl.Slot;
                if (IsBufferDimension(decl.Dimension))
                {
                    if (!scratch.OutputBuffers.TryGetValue(slot, out var updatedData) ||
                        !_boundComputeOutputBuffers.TryGetValue(slot, out var handle) || !handle.IsValid)
                    {
                        continue;
                    }
                    byte[] updated = updatedData.Data;
                    byte[] snapshot = scratch.OutBufferSnapshots[slot];
                    if (updated.AsSpan().SequenceEqual(snapshot))
                    {
                        continue;
                    }
                    var buf = _resources.GetComputeBuffer(handle);
                    uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
                    _gl.BindBuffer(target, buf.GlBuffer);
                    fixed (byte* ptr = updated)
                    {
                        _gl.BufferSubData(target, 0, (nint)Math.Min(buf.ByteSize, updated.LongLength), ptr);
                    }
                }
                else
                {
                    if (!scratch.OutputTextures.TryGetValue(slot, out var updatedTex) ||
                        !_boundComputeOutputTextures.TryGetValue(slot, out var handle) || !handle.IsValid)
                    {
                        continue;
                    }
                    byte[] updated = updatedTex.Pixels;
                    byte[] snapshot = scratch.OutTextureSnapshots[slot];
                    if (updated.AsSpan().SequenceEqual(snapshot))
                    {
                        continue;
                    }
                    var tex = _resources.GetTexture(handle);
                    uint uploadUnit = _shadowActiveUnit >= 0 ? (uint)_shadowActiveUnit : 0u;
                    BindTextureOnUnit(uploadUnit, tex.Target, tex.GlTexture);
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
                    MarkShadowDepthMirrorDirty(tex);
                }
            }
        }
        finally
        {
            _bindingDirty |= GlBindingDirtyFlags.Samplers | GlBindingDirtyFlags.Storage;
            scratch.ClearBindings();
        }
    }

    private static bool IsBufferDimension(DxbcResourceDimension dimension) =>
        dimension is DxbcResourceDimension.Buffer or DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer;

    private static int CheckArrayByteSize(long byteSize, string label)
    {
        if (byteSize > Array.MaxLength)
        {
            throw new OverflowException($"{label} {byteSize} exceeds supported array size.");
        }
        return (int)byteSize;
    }

    private byte[] ReadBufferBytes(GlBufferResource buffer)
    {
        if (buffer.CpuShadow != null)
        {
            return buffer.CpuShadow;
        }
        return ReadGlBufferBytes(buffer.GlBuffer, buffer.ByteSize);
    }

    private byte[] ReadBufferBytesForCompute(GlBufferResource buffer, Dictionary<int, byte[]> scratchCache, int slot)
    {
        int byteSize = CheckArrayByteSize(buffer.ByteSize, "Buffer readback size");
        if (buffer.CpuShadow != null)
        {
            if (buffer.CpuShadow.Length == byteSize)
            {
                return buffer.CpuShadow;
            }
            if (buffer.CpuShadow.Length > byteSize)
            {
                byte[] exact = CpuComputeFallbackScratch.GetOrResize(scratchCache, slot, byteSize);
                buffer.CpuShadow.AsSpan(0, byteSize).CopyTo(exact);
                return exact;
            }
        }
        byte[] dst = CpuComputeFallbackScratch.GetOrResize(scratchCache, slot, byteSize);
        ReadGlBufferInto(buffer.GlBuffer, dst);
        return dst;
    }

    private void ReadBufferRangeInto(GlBufferResource buffer, int byteOffset, Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return;
        }
        if (buffer.CpuShadow != null && byteOffset + destination.Length <= buffer.CpuShadow.Length)
        {
            buffer.CpuShadow.AsSpan(byteOffset, destination.Length).CopyTo(destination);
            return;
        }
        _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, buffer.GlBuffer);
        fixed (byte* ptr = destination)
        {
            _gl.GetBufferSubData(GlDispatchTable.GL_COPY_READ_BUFFER, byteOffset, destination.Length, ptr);
        }
    }

    private byte[] ReadGlBufferBytes(uint glBuffer, long byteSize)
    {
        var data = new byte[CheckArrayByteSize(byteSize, "Buffer readback size")];
        ReadGlBufferInto(glBuffer, data);
        return data;
    }

    private void ReadGlBufferInto(uint glBuffer, Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return;
        }
        _gl.BindBuffer(GlDispatchTable.GL_COPY_READ_BUFFER, glBuffer);
        fixed (byte* ptr = destination)
        {
            _gl.GetBufferSubData(GlDispatchTable.GL_COPY_READ_BUFFER, 0, destination.Length, ptr);
        }
    }

    private DxbcComputeBufferData ReadStructuredSourceForCompute(
        BoundStructuredSource source, Dictionary<int, byte[]> scratchCache, int slot)
    {
        if (source.ComputeBuffer.IsValid)
        {
            var cb = _resources.GetComputeBuffer(source.ComputeBuffer);
            byte[] dst = CpuComputeFallbackScratch.GetOrResize(scratchCache, slot, CheckArrayByteSize(cb.ByteSize, "Buffer readback size"));
            ReadGlBufferInto(cb.GlBuffer, dst);
            return new DxbcComputeBufferData(cb.ElementCount, cb.ElementStride, dst);
        }
        if (source.Buffer.IsValid)
        {
            var b = _resources.GetBuffer(source.Buffer);
            int stride = Math.Max(4, b.StructureStride);
            return new DxbcComputeBufferData(checked((int)(b.ByteSize / stride)), stride, ReadBufferBytesForCompute(b, scratchCache, slot));
        }
        var ab = _resources.GetAppendBuffer(source.AppendBuffer);
        int appendBytes = CheckArrayByteSize(checked((long)ab.Capacity * ab.ElementStride), "Buffer readback size");
        byte[] appendDst = CpuComputeFallbackScratch.GetOrResize(scratchCache, slot, appendBytes);
        ReadGlBufferInto(ab.DataBuffer, appendDst);
        return new DxbcComputeBufferData(ab.Capacity, ab.ElementStride, appendDst);
    }

    private DxbcComputeTextureData ReadTextureForCompute(GlTextureResource tex, Dictionary<int, byte[]> scratchCache, int slot)
    {
        var imgFmt = MapToDxbcImageFormat(tex.Desc.Format);
        int bpp = PreviewTextureFormatInfo.GetBytesPerBlock(tex.Desc.Format);
        long byteCountLong = checked((long)tex.Desc.Width * tex.Desc.Height * Math.Max(1, tex.Desc.ArraySize) * bpp);
        byte[] pixels = CpuComputeFallbackScratch.GetOrResize(scratchCache, slot, CheckArrayByteSize(byteCountLong, "Texture compute readback size"));
        uint readUnit = _shadowActiveUnit >= 0 ? (uint)_shadowActiveUnit : 0u;
        BindTextureOnUnit(readUnit, tex.Target, tex.GlTexture);
        _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
        fixed (byte* ptr = pixels)
        {
            _gl.GetTexImage(tex.Target, 0, tex.Format.PixelFormat, tex.Format.PixelType, ptr);
        }
        return new DxbcComputeTextureData(tex.Desc.Width, tex.Desc.Height, tex.Desc.ArraySize, imgFmt, pixels);
    }

    private void ApplyGraphicsBindings(GlGraphicsPipelineResource pipeline)
    {
        bool pipelineChanged = !ReferenceEquals(_lastAppliedGraphicsPipeline, pipeline)
            || (_bindingDirty & GlBindingDirtyFlags.Pipeline) != 0;
        bool needUniforms = pipelineChanged || (_bindingDirty & GlBindingDirtyFlags.Uniforms) != 0;
        bool needSamplers = pipelineChanged || (_bindingDirty & GlBindingDirtyFlags.Samplers) != 0;
        bool needStorage = pipelineChanged || (_bindingDirty & GlBindingDirtyFlags.Storage) != 0;
        if (needUniforms)
        {
            BindUniformBuffers(pipeline.Translated.UniformBuffers, pipeline.Generated);
            _bindingDirty &= ~GlBindingDirtyFlags.Uniforms;
        }
        if (needSamplers)
        {
            int prevInvSeq = _textureUnitInvalidationSeq;
            BindCombinedSamplers(pipeline.Translated.CombinedSamplers, pipeline.Generated);
            if (pipeline.Bindless != null) BindTextureHandles(pipeline.Bindless);
            if (_textureUnitInvalidationSeq == prevInvSeq)
            {
                _bindingDirty &= ~GlBindingDirtyFlags.Samplers;
            }
            if ((_bindingDirty & GlBindingDirtyFlags.Storage) != 0)
            {
                needStorage = true;
            }
        }
        if (needStorage)
        {
            int prevInvSeq = _textureUnitInvalidationSeq;
            BindStorageBuffers(pipeline.Translated.StorageBuffers, pipeline.Generated);
            if (_textureUnitInvalidationSeq == prevInvSeq)
            {
                _bindingDirty &= ~GlBindingDirtyFlags.Storage;
            }
        }
        if (pipelineChanged)
        {
            _bindingDirty &= ~GlBindingDirtyFlags.Pipeline;
            _lastAppliedGraphicsPipeline = pipeline;
        }
    }

    private void MarkShadowDepthMirrorDirty(GlTextureResource tex)
    {
        tex.ShadowDepthMirrorDirty = true;
        if (tex.ShadowDepthMirror != 0)
        {
            _bindingDirty |= GlBindingDirtyFlags.Samplers;
        }
    }

    private void BindUniformBuffers(IReadOnlyList<GlslUniformBufferBinding> bindings, bool generated = false)
    {
        for (int i = 0; i < bindings.Count; i++)
        {
            var ub = bindings[i];
            var stage = MapFromDxbcStage(ub.Stage);
            if (_boundConstantBuffers.TryGetValue((stage, ub.DxbcSlot), out var bound) && bound.Handle.IsValid)
            {
                var buf = _resources.GetBuffer(bound.Handle);
                if (bound.ByteOffset > 0 || bound.ByteSize > 0)
                {
                    long remaining = Math.Max(1L, buf.ByteSize - bound.ByteOffset);
                    long size = bound.ByteSize > 0 ? Math.Min(bound.ByteSize, remaining) : remaining;
                    BindUniformBufferRange((uint)ub.BindingPoint, buf.GlBuffer, bound.ByteOffset, (nint)size);
                }
                else
                {
                    BindUniformBufferBase((uint)ub.BindingPoint, buf.GlBuffer);
                }
            }
            else
            {
                if (generated)
                    throw new InvalidDataException($"Missing {stage} buffer {ub.DxbcSlot} for {ub.GlslBlockName}.");
                long requestedBytes = Math.Max(16L, (long)ub.Vec4Count * 16L);
                nint size = (nint)Math.Min(requestedBytes, ZeroFallbackBufferBytes);
                BindUniformBufferRange((uint)ub.BindingPoint, EnsureZeroFallbackBuffer(), 0, size);
            }
        }
    }

    private void BindCombinedSamplers(IReadOnlyList<GlslCombinedSamplerBinding> bindings, bool generated = false)
    {
        for (int i = 0; i < bindings.Count; i++)
        {
            var cs = bindings[i];
            if (cs.IsBindless) continue;
            uint unit = (uint)cs.TextureUnit;
            var stage = MapFromDxbcStage(cs.Stage);
            uint expectedTarget = MapSamplerTarget(cs.Dimension, cs.IsMultisampled);
            bool boundFallback = false;
            uint finalTarget;
            uint finalTexture;
            if (_boundTextures.TryGetValue((stage, cs.TextureSlot), out var texHandle) && texHandle.IsValid)
            {
                var tex = _resources.GetTexture(texHandle);
                if (tex.Target != expectedTarget)
                {
                    if (generated)
                        throw new InvalidDataException($"Texture {cs.TextureSlot} does not match {cs.Dimension} for {cs.GlslUniformName}.");
                    finalTarget = expectedTarget;
                    finalTexture = EnsureZeroFallbackTexture(expectedTarget, cs.IsShadowComparison, cs.ReturnType);
                    boundFallback = true;
                }
                else if (cs.IsShadowComparison && tex.Desc.Format == PreviewTextureFormat.R32Float
                    && tex.Target is GlDispatchTable.GL_TEXTURE_2D
                        or GlDispatchTable.GL_TEXTURE_2D_ARRAY
                        or GlDispatchTable.GL_TEXTURE_CUBE_MAP
                        or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
                {
                    finalTarget = tex.Target;
                    if (tex.ShadowDepthMirror == 0 || tex.ShadowDepthMirrorDirty)
                    {
                        uint oldMirror = tex.ShadowDepthMirror;
                        try
                        {
                            finalTexture = _textureUploader.EnsureShadowDepthMirror(tex);
                        }
                        catch
                        {
                            if (oldMirror != 0 && tex.ShadowDepthMirror == 0)
                            {
                                InvalidateGlTexture(oldMirror);
                            }
                            throw;
                        }
                        finally
                        {
                            InvalidateActiveTextureUnit();
                        }
                    }
                    else
                    {
                        finalTexture = tex.ShadowDepthMirror;
                    }
                }
                else
                {
                    finalTarget = tex.Target;
                    int boundMip = _boundTextureMips.TryGetValue((stage, cs.TextureSlot), out int m) ? m : 0;
                    if (boundMip > 0)
                    {
                        if (TryEnsurePerMipTextureView(tex, boundMip, unit, out uint mipView))
                        {
                            finalTexture = mipView;
                        }
                        else
                        {
                            finalTexture = tex.GlTexture;
                            ApplyMutableMipRange(tex, boundMip, boundMip, unit);
                        }
                    }
                    else
                    {
                        if (tex.HasMutableMipClamp)
                        {
                            ApplyMutableMipRange(tex, 0, Math.Max(0, tex.Desc.MipLevels - 1), unit);
                        }
                        finalTexture = tex.GlTexture;
                    }
                }
            }
            else
            {
                if (generated)
                    throw new InvalidDataException($"Missing {stage} texture {cs.TextureSlot} for {cs.GlslUniformName}.");
                finalTarget = expectedTarget;
                finalTexture = EnsureZeroFallbackTexture(expectedTarget, cs.IsShadowComparison, cs.ReturnType);
                boundFallback = true;
            }

            BindTextureOnUnit(unit, finalTarget, finalTexture);
            uint finalSampler = 0;
            if (!boundFallback && cs.SamplerSlot >= 0 && _boundSamplers.TryGetValue((stage, cs.SamplerSlot), out var samplerHandle) && samplerHandle.IsValid)
            {
                finalSampler = _resources.GetSampler(samplerHandle).GlSampler;
            }
            else if (generated && cs.SamplerSlot >= 0)
                throw new InvalidDataException($"Missing {stage} sampler {cs.SamplerSlot} for {cs.GlslUniformName}.");
            BindSamplerOnUnit(unit, finalSampler);
        }
    }

    private void BindStorageBuffers(IReadOnlyList<GlslStorageBufferBinding> bindings, bool generated = false)
    {
        for (int i = 0; i < bindings.Count; i++)
        {
            var sb = bindings[i];
            var stage = MapFromDxbcStage(sb.Stage);
            if (sb.IsAppendBuffer)
            {
                if (_activeAppendTarget.IsValid)
                {
                    var append = _resources.GetAppendBuffer(_activeAppendTarget);
                    BindStorageBufferBase((uint)sb.BindingPoint, append.DataBuffer);
                    if (sb.CounterBindingPoint >= 0)
                    {
                        BindStorageBufferBase((uint)sb.CounterBindingPoint, append.CounterBuffer);
                    }
                }
                else
                {
                    uint sink = EnsureZeroFallbackUavBuffer();
                    BindStorageBufferBase((uint)sb.BindingPoint, sink);
                    if (sb.CounterBindingPoint >= 0)
                    {
                        BindStorageBufferBase((uint)sb.CounterBindingPoint, sink);
                    }
                }
                continue;
            }

            if (sb.IsUnorderedAccess && stage == ShaderPreviewProgramKind.Compute)
            {
                if (_boundComputeOutputBuffers.TryGetValue(sb.DxbcSlot, out var uavHandle) && uavHandle.IsValid)
                {
                    var buf = _resources.GetComputeBuffer(uavHandle);
                    BindStorageBufferBase((uint)sb.BindingPoint, buf.GlBuffer);
                }
                else
                {
                    if (generated)
                        throw new InvalidDataException($"Missing writable storage buffer {sb.DxbcSlot} for {sb.GlslName}.");
                    BindStorageBufferBase((uint)sb.BindingPoint, EnsureZeroFallbackUavBuffer());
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
                    uint unit = (uint)sb.TextureUnit;
                    BindTextureOnUnit(unit, GlDispatchTable.GL_TEXTURE_BUFFER, tboTex);
                    BindSamplerOnUnit(unit, 0);
                }
                else
                {
                    BindStorageBufferBase((uint)sb.BindingPoint, glBuf);
                }
            }
            else if (generated)
                throw new InvalidDataException($"Missing {stage} storage buffer {sb.DxbcSlot} for {sb.GlslName}.");
            else if (sb.UsesTextureBuffer)
            {
                uint unit = (uint)sb.TextureUnit;
                uint tbo = EnsureZeroFallbackTbo();
                BindTextureOnUnit(unit, GlDispatchTable.GL_TEXTURE_BUFFER, tbo);
                BindSamplerOnUnit(unit, 0);
            }
            else
            {
                BindStorageBufferBase((uint)sb.BindingPoint, EnsureZeroFallbackUavBuffer());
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
        uint fallbackBuffer = EnsureZeroFallbackBuffer();
        try
        {
            _zeroFallbackTbo = _bufferAllocator.CreateBufferTexture(fallbackBuffer);
            return _zeroFallbackTbo;
        }
        finally
        {
            InvalidateActiveTextureUnit();
        }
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
                InvalidateActiveTextureUnit();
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
            if (b.TboTexture == 0)
            {
                try
                {
                    b.TboTexture = _bufferAllocator.CreateBufferTexture(b.GlBuffer);
                }
                finally
                {
                    InvalidateActiveTextureUnit();
                }
            }
            return b.TboTexture;
        }
        if (src.ComputeBuffer.IsValid)
        {
            var cb = _resources.GetComputeBuffer(src.ComputeBuffer);
            if (cb.TboTexture == 0)
            {
                try
                {
                    cb.TboTexture = _bufferAllocator.CreateBufferTexture(cb.GlBuffer);
                }
                finally
                {
                    InvalidateActiveTextureUnit();
                }
            }
            return cb.TboTexture;
        }
        throw new NotSupportedException("Append buffers cannot be bound as GL 4.1 texture buffers.");
    }

    private void BindPipelineVao(GlGraphicsPipelineResource pipeline, GlBufferResource? indexBuffer)
    {
        uint indexGlBuffer = indexBuffer?.GlBuffer ?? 0u;
        if ((_bindingDirty & GlBindingDirtyFlags.VertexStreams) == 0
            && _lastAppliedVaoIsConstantFree
            && ReferenceEquals(_lastAppliedGraphicsPipeline, pipeline)
            && ReferenceEquals(_lastAppliedIndexBuffer, indexBuffer)
            && _lastAppliedIndexGlBuffer == indexGlBuffer
            && _shadowVao != 0)
        {
            return;
        }

        var attrs = pipeline.VertexAttributes;
        bool hasConstantStream = false;
        var keyBuilder = new VaoCacheKeyBuilder(pipeline.Vao, indexGlBuffer);
        for (int i = 0; i < attrs.Length; i++)
        {
            int inputSlot = attrs[i].InputSlot;
            if ((uint)inputSlot >= (uint)_boundVertexStreamCount ||
                _boundVertexStreams[inputSlot] is not { Buffer: not null } stream)
            {
                throw new InvalidOperationException($"No vertex buffer is bound to input slot {inputSlot}.");
            }
            if (stream.Stride == 0)
            {
                hasConstantStream = true;
            }
            else
            {
                keyBuilder.SetStream(inputSlot, stream.Buffer.GlBuffer, stream.Stride, stream.Offset);
            }
        }

        if (hasConstantStream)
        {
            BindVertexArray(pipeline.Vao);
            if (indexBuffer != null)
            {
                _gl.BindBuffer(GlDispatchTable.GL_ELEMENT_ARRAY_BUFFER, indexBuffer.GlBuffer);
            }
            ConfigureVaoAttributes(attrs, allowConstantStreams: true);
            _lastAppliedGraphicsPipeline = pipeline;
            _lastAppliedIndexBuffer = indexBuffer;
            _lastAppliedIndexGlBuffer = indexGlBuffer;
            _lastAppliedVaoIsConstantFree = false;
            return;
        }

        VaoCacheKey key = keyBuilder.Build();
        if (_vaoCache.TryGetValue(key, out uint cachedVao))
        {
            BindVertexArray(cachedVao);
            _bindingDirty &= ~GlBindingDirtyFlags.VertexStreams;
            _lastAppliedGraphicsPipeline = pipeline;
            _lastAppliedIndexBuffer = indexBuffer;
            _lastAppliedIndexGlBuffer = indexGlBuffer;
            _lastAppliedVaoIsConstantFree = true;
            return;
        }

        uint newVao = _gl.GenVertexArray();
        try
        {
            BindVertexArray(newVao);
            if (indexBuffer != null)
            {
                _gl.BindBuffer(GlDispatchTable.GL_ELEMENT_ARRAY_BUFFER, indexBuffer.GlBuffer);
            }
            ConfigureVaoAttributes(attrs, allowConstantStreams: false);
            RegisterCachedVao(in key, newVao);
            _bindingDirty &= ~GlBindingDirtyFlags.VertexStreams;
            _lastAppliedGraphicsPipeline = pipeline;
            _lastAppliedIndexBuffer = indexBuffer;
            _lastAppliedIndexGlBuffer = indexGlBuffer;
            _lastAppliedVaoIsConstantFree = true;
        }
        catch
        {
            if (_shadowVao == newVao)
            {
                _shadowVao = 0;
            }
            _gl.DeleteVertexArray(newVao);
            throw;
        }
    }

    private void ConfigureVaoAttributes(VertexAttributeSlot[] attrs, bool allowConstantStreams)
    {
        uint lastArrayBuffer = 0;
        for (int i = 0; i < attrs.Length; i++)
        {
            var attr = attrs[i];
            var stream = _boundVertexStreams[attr.InputSlot];
            var streamBuffer = stream.Buffer!;
            if (allowConstantStreams && stream.Stride == 0)
            {
                BindConstantVertexAttribute(attr, streamBuffer, stream.Offset + attr.ByteOffset);
                continue;
            }

            if (streamBuffer.GlBuffer != lastArrayBuffer)
            {
                _gl.BindBuffer(GlDispatchTable.GL_ARRAY_BUFFER, streamBuffer.GlBuffer);
                lastArrayBuffer = streamBuffer.GlBuffer;
            }
            _gl.EnableVertexAttribArray((uint)attr.Location);
            _gl.VertexAttribDivisor((uint)attr.Location, 0);
            void* offsetPtr = (void*)(nuint)(stream.Offset + attr.ByteOffset);
            if (attr.Format == PreviewVertexAttributeFormat.Unorm8)
            {
                _gl.VertexAttribPointer((uint)attr.Location, attr.ComponentCount, GlDispatchTable.GL_UNSIGNED_BYTE, 1,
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

    private bool IsTextureImmutable(GlTextureResource tex, uint scratchUnit)
    {
        if (tex.IsImmutableStorage.HasValue)
        {
            return tex.IsImmutableStorage.Value;
        }
        bool immutable = false;
        if (_glGetTexParameteriv != null)
        {
            BindTextureOnUnit(scratchUnit, tex.Target, tex.GlTexture);
            int value = 0;
            _glGetTexParameteriv(tex.Target, GL_TEXTURE_IMMUTABLE_FORMAT, &value);
            immutable = value != 0;
        }
        tex.IsImmutableStorage = immutable;
        return immutable;
    }

    private void ApplyMutableMipRange(GlTextureResource tex, int baseLevel, int maxLevel, uint scratchUnit)
    {
        if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_MULTISAMPLE or GL_TEXTURE_2D_MULTISAMPLE_ARRAY)
        {
            return;
        }
        int defaultMax = Math.Max(0, tex.Desc.MipLevels - 1);
        if (tex.HasMutableMipClamp && tex.MutableBaseMip == baseLevel && tex.MutableMaxMip == maxLevel)
        {
            return;
        }
        if (!tex.HasMutableMipClamp && baseLevel == 0 && maxLevel == defaultMax)
        {
            return;
        }
        BindTextureOnUnit(scratchUnit, tex.Target, tex.GlTexture);
        _gl.TexParameteri(tex.Target, GlDispatchTable.GL_TEXTURE_BASE_LEVEL, baseLevel);
        _gl.TexParameteri(tex.Target, GlDispatchTable.GL_TEXTURE_MAX_LEVEL, maxLevel);
        tex.MutableBaseMip = baseLevel;
        tex.MutableMaxMip = maxLevel;
        tex.HasMutableMipClamp = baseLevel != 0 || maxLevel != defaultMax;
    }

    private bool TryEnsurePerMipTextureView(GlTextureResource tex, int mipLevel, uint scratchUnit, out uint view)
    {
        if (mipLevel < 0 || mipLevel >= Math.Max(1, tex.Desc.MipLevels))
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                $"Sampled texture mip level {mipLevel} is outside range [0, {Math.Max(1, tex.Desc.MipLevels) - 1}].");
        }
        if (tex.PerMipViews != null && tex.PerMipViews.TryGetValue(mipLevel, out uint cached))
        {
            view = cached;
            return true;
        }
        if (_gl.TextureView == null || !IsTextureImmutable(tex, scratchUnit))
        {
            view = 0;
            return false;
        }
        uint created = _gl.GenTexture();
        try
        {
            uint layerCount = tex.Target switch
            {
                GlDispatchTable.GL_TEXTURE_CUBE_MAP => 6u,
                GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY => (uint)Math.Max(6, tex.Desc.ArraySize),
                GL_TEXTURE_1D_ARRAY or GlDispatchTable.GL_TEXTURE_2D_ARRAY => (uint)Math.Max(1, tex.Desc.ArraySize),
                _ => 1u
            };
            _gl.TextureView(created, tex.Target, tex.GlTexture, tex.Format.InternalFormat, (uint)mipLevel, 1u, 0u, layerCount);
            _gl.CheckError("EnsurePerMipTextureView");
            (tex.PerMipViews ??= new Dictionary<int, uint>())[mipLevel] = created;
            view = created;
            return true;
        }
        catch
        {
            if (created != 0) _gl.DeleteTexture(created);
            throw;
        }
    }

    private void BindConstantVertexAttribute(VertexAttributeSlot attr, GlBufferResource buffer, int byteOffset)
    {
        _gl.DisableVertexAttribArray((uint)attr.Location);
        byte[] bytes = buffer.ConstantReadbackCache ??= ReadBufferBytes(buffer);
        if (attr.Format == PreviewVertexAttributeFormat.UInt32 ||
            attr.ComponentType is DxbcComponentType.SInt32 or DxbcComponentType.UInt32)
        {
            if (attr.ComponentType == DxbcComponentType.SInt32)
            {
                int* svals = stackalloc int[4];
                for (int c = 0; c < 4; c++)
                {
                    int pos = byteOffset + c * 4;
                    svals[c] = pos >= 0 && pos + 4 <= bytes.Length
                        ? System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos, 4))
                        : 0;
                }
                _gl.VertexAttribI4iv((uint)attr.Location, svals);
                return;
            }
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
            int count = patchVertices > 0 ? patchVertices : 3;
            if (_shadowPatchVertices != count)
            {
                _gl.PatchParameteri(GlDispatchTable.GL_PATCH_VERTICES, count);
                _shadowPatchVertices = count;
            }
        }
    }

    // Copy, Resolve, Capability Checks & Readback

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = _resources.GetTexture(source);
        var dst = _resources.GetTexture(destination);

        bool useCopyImage = !resolveMultisample && src.Desc.SampleCount == 1 && dst.Desc.SampleCount == 1 &&
            src.Desc.Format == dst.Desc.Format && IsDepthStencilTexture(src) == IsDepthStencilTexture(dst) &&
            src.Desc.Width == dst.Desc.Width && src.Desc.Height == dst.Desc.Height &&
            _caps.SupportsCopyImage && _gl.CopyImageSubData != null &&
            (src.Format.IsCompressed || dst.Format.IsCompressed ||
                src.Target != GlDispatchTable.GL_TEXTURE_2D || dst.Target != GlDispatchTable.GL_TEXTURE_2D ||
                src.Desc.ArraySize > 1 || dst.Desc.ArraySize > 1);
        if (useCopyImage)
        {
            BindReadFramebuffer(0);
            BindDrawFramebuffer(0);
            int copyDepth = Math.Min(
                src.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP ? 6 : src.Desc.ArraySize,
                dst.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP ? 6 : dst.Desc.ArraySize);
            _gl.CopyImageSubData(src.GlTexture, src.Target, 0, 0, 0, 0,
                dst.GlTexture, dst.Target, 0, 0, 0, 0,
                src.Desc.Width, src.Desc.Height, copyDepth);
            if (_gl.MemoryBarrier != null)
            {
                _gl.MemoryBarrier(GlDispatchTable.GL_TEXTURE_FETCH_BARRIER_BIT
                    | GlDispatchTable.GL_TEXTURE_UPDATE_BARRIER_BIT
                    | GlDispatchTable.GL_FRAMEBUFFER_BARRIER_BIT);
            }
            MarkShadowDepthMirrorDirty(dst);
            return;
        }

        ResetWriteMasksForClear();
        SetFramebufferSrgb(false);
        bool srcDepth = IsDepthTexture(src);
        bool dstDepth = IsDepthTexture(dst);
        if (srcDepth != dstDepth)
        {
            throw new InvalidOperationException($"Cannot blit between depth ({src.Desc.Format}) and color ({dst.Desc.Format}) textures.");
        }
        bool depth = srcDepth && dstDepth;
        bool hasStencil = depth && IsDepthStencilTexture(src) && IsDepthStencilTexture(dst);
        uint srcAttachment = depth
            ? (IsDepthStencilTexture(src) ? GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT : GlDispatchTable.GL_DEPTH_ATTACHMENT)
            : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        uint dstAttachment = depth
            ? (IsDepthStencilTexture(dst) ? GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT : GlDispatchTable.GL_DEPTH_ATTACHMENT)
            : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        uint colorBuffer = depth ? GlDispatchTable.GL_NONE : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        uint blitMask = depth
            ? (hasStencil ? GlDispatchTable.GL_DEPTH_BUFFER_BIT | GlDispatchTable.GL_STENCIL_BUFFER_BIT : GlDispatchTable.GL_DEPTH_BUFFER_BIT)
            : GlDispatchTable.GL_COLOR_BUFFER_BIT;
        BindReadFramebuffer(_blitReadFbo);
        BindDrawFramebuffer(_blitDrawFbo);
        try
        {
            if (depth)
            {
                _gl.FramebufferTexture(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, 0, 0);
                _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, 0, 0);
            }
            Attach2DOrMsaa(_blitReadFbo, GlDispatchTable.GL_READ_FRAMEBUFFER, srcAttachment, src, 0, 0);
            Attach2DOrMsaa(_blitDrawFbo, GlDispatchTable.GL_DRAW_FRAMEBUFFER, dstAttachment, dst, 0, 0);
            _gl.ReadBuffer(colorBuffer);
            _gl.DrawBuffer(colorBuffer);
            _gl.BlitFramebuffer(0, 0, src.Desc.Width, src.Desc.Height, 0, 0, dst.Desc.Width, dst.Desc.Height,
                blitMask, GlDispatchTable.GL_NEAREST);
            if (_gl.MemoryBarrier != null)
            {
                _gl.MemoryBarrier(GlDispatchTable.GL_TEXTURE_FETCH_BARRIER_BIT | GlDispatchTable.GL_FRAMEBUFFER_BARRIER_BIT);
            }
        }
        finally
        {
            _gl.FramebufferTexture(GlDispatchTable.GL_READ_FRAMEBUFFER, srcAttachment, 0, 0);
            _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, dstAttachment, 0, 0);
            BindReadFramebuffer(0);
            BindDrawFramebuffer(0);
        }
        MarkShadowDepthMirrorDirty(dst);
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = _resources.GetTexture(source);
        var dst = _resources.GetTexture(destination);
        int w = Math.Max(1, src.Desc.Width >> sourceMip);
        int h = Math.Max(1, src.Desc.Height >> sourceMip);
        int copyDepth = 1;
        if (src.Desc.Dimension == ShaderPreviewTextureDimension.Texture3D
            && dst.Desc.Dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            int srcMipDepth = Math.Max(1, src.Desc.Depth >> sourceMip);
            int dstMipDepth = Math.Max(1, dst.Desc.Depth >> destinationMip);
            if ((uint)sourceSlice >= (uint)srcMipDepth)
            {
                throw new ArgumentOutOfRangeException(nameof(sourceSlice),
                    $"Source 3D texture slice {sourceSlice} is outside mip {sourceMip} depth range [0, {srcMipDepth}).");
            }
            if ((uint)destinationSlice >= (uint)dstMipDepth)
            {
                throw new ArgumentOutOfRangeException(nameof(destinationSlice),
                    $"Destination 3D texture slice {destinationSlice} is outside mip {destinationMip} depth range [0, {dstMipDepth}).");
            }
            copyDepth = Math.Min(srcMipDepth - sourceSlice, dstMipDepth - destinationSlice);
        }

        bool useCopyImage = _caps.SupportsCopyImage && _gl.CopyImageSubData != null
            && src.Desc.Format == dst.Desc.Format
            && IsDepthStencilTexture(src) == IsDepthStencilTexture(dst)
            && (src.Format.IsCompressed || dst.Format.IsCompressed
                || src.Target != GlDispatchTable.GL_TEXTURE_2D
                || dst.Target != GlDispatchTable.GL_TEXTURE_2D);
        if (useCopyImage)
        {
            BindReadFramebuffer(0);
            BindDrawFramebuffer(0);
            _gl.CopyImageSubData(src.GlTexture, src.Target, sourceMip, 0, 0, sourceSlice,
                dst.GlTexture, dst.Target, destinationMip, 0, 0, destinationSlice,
                w, h, copyDepth);
            if (_gl.MemoryBarrier != null)
            {
                _gl.MemoryBarrier(GlDispatchTable.GL_TEXTURE_FETCH_BARRIER_BIT
                    | GlDispatchTable.GL_TEXTURE_UPDATE_BARRIER_BIT
                    | GlDispatchTable.GL_FRAMEBUFFER_BARRIER_BIT);
            }
            MarkShadowDepthMirrorDirty(dst);
            return;
        }

        ResetWriteMasksForClear();
        SetFramebufferSrgb(false);
        bool srcDepth = IsDepthTexture(src);
        bool dstDepth = IsDepthTexture(dst);
        if (srcDepth != dstDepth)
        {
            throw new InvalidOperationException($"Cannot blit between depth ({src.Desc.Format}) and color ({dst.Desc.Format}) textures.");
        }
        bool depth = srcDepth && dstDepth;
        bool hasStencil = depth && IsDepthStencilTexture(src) && IsDepthStencilTexture(dst);
        uint srcAttachment = depth
            ? (IsDepthStencilTexture(src) ? GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT : GlDispatchTable.GL_DEPTH_ATTACHMENT)
            : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        uint dstAttachment = depth
            ? (IsDepthStencilTexture(dst) ? GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT : GlDispatchTable.GL_DEPTH_ATTACHMENT)
            : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        uint colorBuffer = depth ? GlDispatchTable.GL_NONE : GlDispatchTable.GL_COLOR_ATTACHMENT0;
        uint blitMask = depth
            ? (hasStencil ? GlDispatchTable.GL_DEPTH_BUFFER_BIT | GlDispatchTable.GL_STENCIL_BUFFER_BIT : GlDispatchTable.GL_DEPTH_BUFFER_BIT)
            : GlDispatchTable.GL_COLOR_BUFFER_BIT;
        BindReadFramebuffer(_blitReadFbo);
        BindDrawFramebuffer(_blitDrawFbo);
        try
        {
            if (depth)
            {
                _gl.FramebufferTexture(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, 0, 0);
                _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, 0, 0);
            }
            _gl.ReadBuffer(colorBuffer);
            _gl.DrawBuffer(colorBuffer);
            for (int z = 0; z < copyDepth; z++)
            {
                Attach2DOrMsaa(_blitReadFbo, GlDispatchTable.GL_READ_FRAMEBUFFER, srcAttachment, src, sourceMip, sourceSlice + z);
                Attach2DOrMsaa(_blitDrawFbo, GlDispatchTable.GL_DRAW_FRAMEBUFFER, dstAttachment, dst, destinationMip, destinationSlice + z);
                _gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, blitMask, GlDispatchTable.GL_NEAREST);
            }
            if (_gl.MemoryBarrier != null)
            {
                _gl.MemoryBarrier(GlDispatchTable.GL_TEXTURE_FETCH_BARRIER_BIT | GlDispatchTable.GL_FRAMEBUFFER_BARRIER_BIT);
            }
        }
        finally
        {
            _gl.FramebufferTexture(GlDispatchTable.GL_READ_FRAMEBUFFER, srcAttachment, 0, 0);
            _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, dstAttachment, 0, 0);
            BindReadFramebuffer(0);
            BindDrawFramebuffer(0);
        }
        MarkShadowDepthMirrorDirty(dst);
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
        try
        {
            return _readback.TryQueuePresentationReadback(source, width, height);
        }
        finally
        {
            _shadowReadFbo = 0;
        }
    }

    internal bool TryCompletePresentationReadbackInto(Span<byte> destination, ulong timeoutNanoseconds = 0) =>
        _readback.TryCompletePresentationReadbackInto(destination, timeoutNanoseconds);

    internal byte[]? TryCompletePresentationReadback(ulong timeoutNanoseconds = 0) =>
        _readback.TryCompletePresentationReadback(timeoutNanoseconds);

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
    {
        try
        {
            return _readback.ReadPixels(source, width, height, format);
        }
        finally
        {
            _shadowReadFbo = 0;
        }
    }

    internal void CancelPendingPresentationReadback() =>
        _readback.CancelPendingPresentationReadback();

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
    {
        try
        {
            _readback.ReadPixelsInto(source, width, height, format, destination);
        }
        finally
        {
            _shadowReadFbo = 0;
        }
    }

    // Disposal

    public void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        if (_disposed || !handle.IsValid) return;
        using (_context.EnterScope())
        {
            if (_disposed) return;
            if (_activeAppendTarget == handle)
            {
                _activeAppendTarget = default;
                _bindingDirty |= GlBindingDirtyFlags.Storage;
            }
            foreach (var (slot, source) in _boundStructuredBuffers)
                if (source.AppendBuffer == handle)
                {
                    _boundStructuredBuffers.Remove(slot);
                    _bindingDirty |= GlBindingDirtyFlags.Storage;
                }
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
                if (source.ComputeBuffer == handle)
                {
                    _boundStructuredBuffers.Remove(slot);
                    _bindingDirty |= GlBindingDirtyFlags.Storage;
                }
            foreach (var (slot, buffer) in _boundComputeOutputBuffers)
                if (buffer == handle)
                {
                    _boundComputeOutputBuffers.Remove(slot);
                    _bindingDirty |= GlBindingDirtyFlags.Storage;
                }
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
                if (source.Buffer == handle)
                {
                    _boundStructuredBuffers.Remove(slot);
                    _bindingDirty |= GlBindingDirtyFlags.Storage;
                }
            foreach (var (slot, buffer) in _boundConstantBuffers)
                if (buffer.Handle == handle)
                {
                    _boundConstantBuffers.Remove(slot);
                    _bindingDirty |= GlBindingDirtyFlags.Uniforms;
                }
            for (int i = 0; i < _boundVertexStreamCount; i++)
            {
                if (ReferenceEquals(_boundVertexStreams[i].Buffer, resource))
                {
                    _boundVertexStreams[i] = default;
                    _bindingDirty |= GlBindingDirtyFlags.VertexStreams;
                }
            }
            if (ReferenceEquals(_boundIndexBuffer, resource))
            {
                _boundIndexBuffer = null;
                _boundIndexByteOffset = 0;
                _bindingDirty |= GlBindingDirtyFlags.VertexStreams;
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
            if (ReferenceEquals(_lastAppliedGraphicsPipeline, pipeline))
            {
                _lastAppliedGraphicsPipeline = null;
                _bindingDirty |= GlBindingDirtyFlags.Pipeline | GlBindingDirtyFlags.VertexStreams;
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
                if (texture == handle)
                {
                    _boundTextures.Remove(slot);
                    _boundTextureMips.Remove(slot);
                }
            foreach (var (slot, texture) in _boundComputeOutputTextures)
                if (texture == handle)
                {
                    _boundComputeOutputTextures.Remove(slot);
                    _boundComputeOutputTextureMips.Remove(slot);
                }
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
                try { _gl.Disable(GlDispatchTable.GL_FRAMEBUFFER_SRGB); } catch { }
                try { _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST); } catch { }
                try { _gl.Disable(GlDispatchTable.GL_POLYGON_OFFSET_FILL); } catch { }
                try { _gl.ColorMask(1, 1, 1, 1); } catch { }
                try { _gl.DepthMask(1); } catch { }
                try { _gl.StencilMaskSeparate(GlDispatchTable.GL_FRONT_AND_BACK, 0xFF); } catch { }
                try { _gl.UseProgram(0); } catch { }
                try { _gl.BindVertexArray(0); } catch { }
                try { _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0); } catch { }

                try { _textureUploader?.DisposeShadowMirrorResources(); }
                catch (Exception ex) { AssetStudio.Logger.Warning($"OpenGL shadow mirror dispose failed: {ex.Message}"); }
                try { _readback?.Dispose(); }
                catch (Exception ex) { AssetStudio.Logger.Warning($"OpenGlReadback dispose failed: {ex.Message}"); }
                try { _resources.Dispose(); }
                catch (Exception ex) { AssetStudio.Logger.Warning($"OpenGlResourceTable dispose failed: {ex.Message}"); }
                try { _pipelines?.DisposePrograms(); }
                catch (Exception ex) { AssetStudio.Logger.Warning($"OpenGlPipelineCompiler program dispose failed: {ex.Message}"); }
                if (_zeroFallbackTbo != 0) try { _gl.DeleteTexture(_zeroFallbackTbo); } catch { }
                foreach (var fallbackTex in _zeroFallbackTextures.Values)
                {
                    if (fallbackTex.Texture != 0) try { _gl.DeleteTexture(fallbackTex.Texture); } catch { }
                }
                if (_zeroFallbackBuffer != 0) try { _gl.DeleteBuffer(_zeroFallbackBuffer); } catch { }
                if (_zeroFallbackUavBuffer != 0) try { _gl.DeleteBuffer(_zeroFallbackUavBuffer); } catch { }
                foreach (uint cachedFbo in _fboCache.Values)
                {
                    if (cachedFbo != 0) try { _gl.DeleteFramebuffer(cachedFbo); } catch { }
                }
                foreach (uint cachedVao in _vaoCache.Values)
                {
                    if (cachedVao != 0) try { _gl.DeleteVertexArray(cachedVao); } catch { }
                }
                if (_emptyVao != 0) try { _gl.DeleteVertexArray(_emptyVao); } catch { }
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
                _pipelines?.ClearWithoutContext();
            }
        }
        finally
        {
            _fboCache.Clear();
            _fboByTexture.Clear();
            _vaoCache.Clear();
            _vaoByPipeline.Clear();
            _vaoByBuffer.Clear();
            _cpuComputeScratch = null;
            _boundConstantBuffers.Clear();
            _boundTextures.Clear();
            _boundSamplers.Clear();
            _boundStructuredBuffers.Clear();
            _boundComputeOutputBuffers.Clear();
            _boundComputeOutputTextures.Clear();
            _boundComputeOutputTextureMips.Clear();
            _boundTextureMips.Clear();
            _zeroFallbackTbo = 0;
            _zeroFallbackTextures.Clear();
            _zeroFallbackTextureBytes = 0L;
            _zeroFallbackBuffer = 0;
            _zeroFallbackUavBuffer = 0;
            _resources.OomEvictionCallback = null;
            _resources.TrimReadbackCallback = null;
            _resources.GlTextureInvalidatedCallback = null;
            _resources.GlBufferInvalidatedCallback = null;
            _resources.GlSamplerInvalidatedCallback = null;
            _resources.GlVaoInvalidatedCallback = null;
            _resources.GlProgramInvalidatedCallback = null;
            _resources.GlActiveTextureInvalidatedCallback = null;
            ResetShadowState();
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

    private uint GetOrCreateDrawFbo(in FboCacheKey key)
    {
        if (_fboCache.TryGetValue(key, out uint existing))
        {
            return existing;
        }

        uint fbo = _gl.GenFramebuffer();
        try
        {
            BindDrawFramebuffer(fbo);
            if (key.ColorCount > 0)
            {
                uint* drawBufs = stackalloc uint[8];
                for (int i = 0; i < key.ColorCount; i++)
                {
                    uint attachment = GlDispatchTable.GL_COLOR_ATTACHMENT0 + (uint)i;
                    AttachFboColorKey(attachment, key.GetColor(i));
                    drawBufs[i] = attachment;
                }
                _gl.DrawBuffers(key.ColorCount, drawBufs);
            }
            else
            {
                _gl.DrawBuffer(GlDispatchTable.GL_NONE);
            }

            if (key.HasDepth)
            {
                AttachFboDepthKey(key.Depth);
            }

            uint status = _gl.CheckFramebufferStatus(GlDispatchTable.GL_DRAW_FRAMEBUFFER);
            if (status != GlDispatchTable.GL_FRAMEBUFFER_COMPLETE)
            {
                throw new InvalidOperationException($"OpenGL render pass FBO is incomplete (0x{status:X4}).");
            }

            _fboCache.Add(key, fbo);
            RegisterFboTextureLinks(in key);
            return fbo;
        }
        catch
        {
            if (_shadowDrawFbo == fbo)
            {
                _shadowDrawFbo = 0;
            }
            _gl.DeleteFramebuffer(fbo);
            BindDrawFramebuffer(0);
            throw;
        }
    }

    private void RegisterFboTextureLinks(in FboCacheKey key)
    {
        for (int i = 0; i < key.ColorCount; i++)
        {
            AddFboTextureLink(key.GetColor(i).GlTexture, in key);
        }
        if (key.HasDepth)
        {
            AddFboTextureLink(key.Depth.GlTexture, in key);
        }
    }

    private void AddFboTextureLink(uint glTexture, in FboCacheKey key)
    {
        if (glTexture == 0)
        {
            return;
        }
        if (!_fboByTexture.TryGetValue(glTexture, out var list))
        {
            list = new List<FboCacheKey>(2);
            _fboByTexture.Add(glTexture, list);
        }
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Equals(key))
            {
                return;
            }
        }
        list.Add(key);
    }

    private void RemoveFboTextureLink(uint glTexture, in FboCacheKey key)
    {
        if (glTexture == 0 || !_fboByTexture.TryGetValue(glTexture, out var list))
        {
            return;
        }
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].Equals(key))
            {
                list.RemoveAt(i);
            }
        }
        if (list.Count == 0)
        {
            _fboByTexture.Remove(glTexture);
        }
    }

    private void RegisterCachedVao(in VaoCacheKey key, uint vao)
    {
        _vaoCache.Add(key, vao);
        AddVaoIndexLink(_vaoByPipeline, key.PipelineVao, in key);
        if (key.IndexBuffer != 0)
        {
            AddVaoIndexLink(_vaoByBuffer, key.IndexBuffer, in key);
        }
        for (int i = 0; i < 8; i++)
        {
            uint vb = key.GetStream(i).GlBuffer;
            if (vb != 0)
            {
                AddVaoIndexLink(_vaoByBuffer, vb, in key);
            }
        }
    }

    private static void AddVaoIndexLink(Dictionary<uint, List<VaoCacheKey>> map, uint id, in VaoCacheKey key)
    {
        if (!map.TryGetValue(id, out var list))
        {
            list = new List<VaoCacheKey>(2);
            map.Add(id, list);
        }
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Equals(key))
            {
                return;
            }
        }
        list.Add(key);
    }

    private static void RemoveVaoIndexLink(Dictionary<uint, List<VaoCacheKey>> map, uint id, in VaoCacheKey key)
    {
        if (id == 0 || !map.TryGetValue(id, out var list))
        {
            return;
        }
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].Equals(key))
            {
                list.RemoveAt(i);
            }
        }
        if (list.Count == 0)
        {
            map.Remove(id);
        }
    }

    private void EvictCachedVao(in VaoCacheKey key, uint skipPipeline = 0, uint skipBuffer = 0)
    {
        if (!_vaoCache.Remove(key, out uint vao))
        {
            return;
        }
        if (key.PipelineVao != skipPipeline)
        {
            RemoveVaoIndexLink(_vaoByPipeline, key.PipelineVao, in key);
        }
        if (key.IndexBuffer != 0 && key.IndexBuffer != skipBuffer)
        {
            RemoveVaoIndexLink(_vaoByBuffer, key.IndexBuffer, in key);
        }
        for (int i = 0; i < 8; i++)
        {
            uint vb = key.GetStream(i).GlBuffer;
            if (vb != 0 && vb != skipBuffer)
            {
                RemoveVaoIndexLink(_vaoByBuffer, vb, in key);
            }
        }
        if (_shadowVao == vao)
        {
            BindVertexArray(0);
        }
        if (!_disposed && vao != 0)
        {
            _gl.DeleteVertexArray(vao);
        }
    }

    private void InvalidateGlTexture(uint glTexture)
    {
        if (glTexture == 0)
        {
            return;
        }
        for (int i = 0; i < _shadowTextureUnits.Length; i++)
        {
            if (_shadowTextureUnits[i].LastTexture == glTexture)
            {
                _shadowTextureUnits[i].LastTarget = 0;
                _shadowTextureUnits[i].LastTexture = 0;
            }
        }
        _textureUnitInvalidationSeq++;
        _bindingDirty |= GlBindingDirtyFlags.Samplers | GlBindingDirtyFlags.Storage;
        if (_fboByTexture.Remove(glTexture, out var keys))
        {
            for (int i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                if (!_fboCache.Remove(key, out uint cachedFbo))
                {
                    continue;
                }
                for (int c = 0; c < key.ColorCount; c++)
                {
                    uint other = key.GetColor(c).GlTexture;
                    if (other != glTexture)
                    {
                        RemoveFboTextureLink(other, in key);
                    }
                }
                if (key.HasDepth && key.Depth.GlTexture != glTexture)
                {
                    RemoveFboTextureLink(key.Depth.GlTexture, in key);
                }
                if (_shadowDrawFbo == cachedFbo)
                {
                    _shadowDrawFbo = 0;
                }
                if (!_disposed && cachedFbo != 0)
                {
                    _gl.DeleteFramebuffer(cachedFbo);
                }
            }
        }
    }

    private void InvalidateGlBuffer(uint glBuffer)
    {
        if (glBuffer == 0)
        {
            return;
        }
        for (int i = 0; i < _shadowUbos.Length; i++)
        {
            if (_shadowUbos[i].GlBuffer == glBuffer)
            {
                _shadowUbos[i] = default;
            }
        }
        for (int i = 0; i < _shadowSsbos.Length; i++)
        {
            if (_shadowSsbos[i].GlBuffer == glBuffer)
            {
                _shadowSsbos[i] = default;
            }
        }
        _bindingDirty |= GlBindingDirtyFlags.Uniforms | GlBindingDirtyFlags.Storage | GlBindingDirtyFlags.VertexStreams;
        if (_vaoByBuffer.Remove(glBuffer, out var keys))
        {
            for (int i = 0; i < keys.Count; i++)
            {
                EvictCachedVao(keys[i], skipBuffer: glBuffer);
            }
        }
    }

    private void InvalidateGlSampler(uint glSampler)
    {
        if (glSampler == 0)
        {
            return;
        }
        for (int i = 0; i < _shadowTextureUnits.Length; i++)
        {
            if (_shadowTextureUnits[i].HasSampler && _shadowTextureUnits[i].Sampler == glSampler)
            {
                _shadowTextureUnits[i].HasSampler = false;
                _shadowTextureUnits[i].Sampler = 0;
            }
        }
        _textureUnitInvalidationSeq++;
        _bindingDirty |= GlBindingDirtyFlags.Samplers;
    }

    private void InvalidateGlVao(uint pipelineVao)
    {
        if (pipelineVao == 0)
        {
            return;
        }
        if (_shadowVao == pipelineVao)
        {
            _shadowVao = 0;
        }
        _bindingDirty |= GlBindingDirtyFlags.Pipeline | GlBindingDirtyFlags.VertexStreams;
        _lastAppliedGraphicsPipeline = null;
        _lastAppliedVaoIsConstantFree = false;
        if (_vaoByPipeline.Remove(pipelineVao, out var keys))
        {
            for (int i = 0; i < keys.Count; i++)
            {
                EvictCachedVao(keys[i], skipPipeline: pipelineVao);
            }
        }
    }

    private void InvalidateGlProgram(uint program)
    {
        if (program != 0 && _shadowProgram == program)
        {
            _shadowProgram = 0;
        }
    }

    private void InvalidateActiveTextureUnit()
    {
        _textureUnitInvalidationSeq++;
        _bindingDirty |= GlBindingDirtyFlags.Samplers | GlBindingDirtyFlags.Storage;
        if (_shadowActiveUnit >= 0 && _shadowActiveUnit < _shadowTextureUnits.Length)
        {
            _shadowTextureUnits[_shadowActiveUnit].LastTarget = 0;
            _shadowTextureUnits[_shadowActiveUnit].LastTexture = 0;
            return;
        }
        for (int i = 0; i < _shadowTextureUnits.Length; i++)
        {
            _shadowTextureUnits[i].LastTarget = 0;
            _shadowTextureUnits[i].LastTexture = 0;
        }
    }

    private void ResetShadowState()
    {
        _bindingDirty = GlBindingDirtyFlags.All;
        _lastAppliedGraphicsPipeline = null;
        _lastAppliedIndexBuffer = null;
        _lastAppliedIndexGlBuffer = 0;
        _lastAppliedVaoIsConstantFree = false;
        _shadowProgram = 0;
        _shadowDrawFbo = 0;
        _shadowReadFbo = 0;
        _shadowVao = 0;
        _hasShadowViewport = false;
        _hasShadowScissorTest = false;
        _hasShadowScissorRect = false;
        _hasShadowFramebufferSrgb = false;
        _hasShadowFrontFace = false;
        _hasShadowCull = false;
        _hasShadowCullFace = false;
        _hasShadowDepthClamp = false;
        _hasShadowPolyOffset = false;
        _hasShadowPolyOffsetValues = false;
        _hasShadowMultisample = false;
        _hasShadowAlphaToCov = false;
        _hasShadowDepthTest = false;
        _hasShadowDepthFunc = false;
        _hasShadowDepthMask = false;
        _hasShadowStencilTest = false;
        _hasShadowStencilFrontFunc = false;
        _hasShadowStencilFrontOp = false;
        _hasShadowStencilBackFunc = false;
        _hasShadowStencilBackOp = false;
        _hasShadowStencilWriteMask = false;
        _shadowPatchVertices = 0;
        _hasShadowGlobalColorMask = false;
        _shadowAllRtsMatchGlobalMask = false;
        _hasShadowGlobalBlendEnable = false;
        _shadowAllRtsMatchGlobalBlendEnable = false;
        _hasShadowGlobalBlendFunc = false;
        _shadowAllRtsMatchGlobalBlendFunc = false;
        _hasShadowGlobalBlendEq = false;
        _shadowAllRtsMatchGlobalBlendEq = false;
        Array.Clear(_shadowRtBlendFuncValid);
        Array.Clear(_shadowRtBlendEqValid);
        _shadowActiveUnit = -1;
        Array.Clear(_shadowTextureUnits);
        Array.Clear(_shadowUbos);
        Array.Clear(_shadowSsbos);
    }

    private void UseProgram(uint program)
    {
        if (_shadowProgram != program)
        {
            _gl.UseProgram(program);
            _shadowProgram = program;
        }
    }

    private void BindDrawFramebuffer(uint fbo)
    {
        if (_shadowDrawFbo != fbo)
        {
            _gl.BindFramebuffer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, fbo);
            _shadowDrawFbo = fbo;
        }
    }

    private void BindReadFramebuffer(uint fbo)
    {
        if (_shadowReadFbo != fbo)
        {
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, fbo);
            _shadowReadFbo = fbo;
        }
    }

    private void BindVertexArray(uint vao)
    {
        if (_shadowVao != vao)
        {
            _gl.BindVertexArray(vao);
            _shadowVao = vao;
        }
    }

    private void SetViewport(int x, int y, int width, int height)
    {
        if (!_hasShadowViewport || _shadowVpX != x || _shadowVpY != y || _shadowVpW != width || _shadowVpH != height)
        {
            _gl.Viewport(x, y, width, height);
            _hasShadowViewport = true;
            _shadowVpX = x;
            _shadowVpY = y;
            _shadowVpW = width;
            _shadowVpH = height;
        }
    }

    private void SetScissorTest(bool enabled)
    {
        if (!_hasShadowScissorTest || _shadowScissorEnabled != enabled)
        {
            if (enabled) _gl.Enable(GlDispatchTable.GL_SCISSOR_TEST);
            else _gl.Disable(GlDispatchTable.GL_SCISSOR_TEST);
            _hasShadowScissorTest = true;
            _shadowScissorEnabled = enabled;
        }
    }

    private void SetScissorRect(int x, int y, int width, int height)
    {
        if (!_hasShadowScissorRect || _shadowScissorX != x || _shadowScissorY != y || _shadowScissorW != width || _shadowScissorH != height)
        {
            _gl.Scissor(x, y, width, height);
            _hasShadowScissorRect = true;
            _shadowScissorX = x;
            _shadowScissorY = y;
            _shadowScissorW = width;
            _shadowScissorH = height;
        }
    }

    private void SetFramebufferSrgb(bool enabled)
    {
        if (!_hasShadowFramebufferSrgb || _shadowFramebufferSrgb != enabled)
        {
            if (enabled) _gl.Enable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
            else _gl.Disable(GlDispatchTable.GL_FRAMEBUFFER_SRGB);
            _hasShadowFramebufferSrgb = true;
            _shadowFramebufferSrgb = enabled;
        }
    }

    private void SetDepthMask(bool enabled)
    {
        if (!_hasShadowDepthMask || _shadowDepthMask != enabled)
        {
            _gl.DepthMask(enabled ? (byte)1 : (byte)0);
            _hasShadowDepthMask = true;
            _shadowDepthMask = enabled;
        }
    }

    private void SetStencilWriteMask(uint mask)
    {
        if (!_hasShadowStencilWriteMask || _shadowStencilWriteMask != mask)
        {
            _gl.StencilMaskSeparate(GlDispatchTable.GL_FRONT_AND_BACK, mask);
            _hasShadowStencilWriteMask = true;
            _shadowStencilWriteMask = mask;
        }
    }

    private void SetGlobalColorMask(byte mask)
    {
        if (_hasShadowGlobalColorMask && _shadowAllRtsMatchGlobalMask && _shadowGlobalColorMask == mask)
        {
            return;
        }
        _gl.ColorMask(
            (mask & 1) != 0 ? (byte)1 : (byte)0,
            (mask & 2) != 0 ? (byte)1 : (byte)0,
            (mask & 4) != 0 ? (byte)1 : (byte)0,
            (mask & 8) != 0 ? (byte)1 : (byte)0);
        _hasShadowGlobalColorMask = true;
        _shadowAllRtsMatchGlobalMask = true;
        _shadowGlobalColorMask = mask;
        Array.Fill(_shadowRtColorMask, mask);
    }

    private void EnsureTextureUnitCapacity(int unit)
    {
        if (unit >= _shadowTextureUnits.Length)
        {
            int nextSize = _shadowTextureUnits.Length == 0 ? 16 : _shadowTextureUnits.Length;
            while (nextSize <= unit)
            {
                nextSize *= 2;
            }
            Array.Resize(ref _shadowTextureUnits, nextSize);
        }
    }

    private void SetActiveTextureUnit(uint unit)
    {
        int index = (int)unit;
        EnsureTextureUnitCapacity(index);
        if (_shadowActiveUnit != index)
        {
            _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0 + unit);
            _shadowActiveUnit = index;
        }
    }

    private void BindTextureOnUnit(uint unit, uint target, uint texture)
    {
        int index = (int)unit;
        EnsureTextureUnitCapacity(index);
        ref var slot = ref _shadowTextureUnits[index];
        if (slot.LastTarget == target && slot.LastTexture == texture)
        {
            return;
        }
        SetActiveTextureUnit(unit);
        _gl.BindTexture(target, texture);
        slot.LastTarget = target;
        slot.LastTexture = texture;
    }

    private void BindSamplerOnUnit(uint unit, uint sampler)
    {
        int index = (int)unit;
        EnsureTextureUnitCapacity(index);
        ref var slot = ref _shadowTextureUnits[index];
        if (slot.HasSampler && slot.Sampler == sampler)
        {
            return;
        }
        _gl.BindSampler(unit, sampler);
        slot.HasSampler = true;
        slot.Sampler = sampler;
    }

    private static void EnsureBufferShadowCapacity(ref IndexedBufferShadow[] table, int index)
    {
        if (index >= table.Length)
        {
            int nextSize = table.Length == 0 ? 16 : table.Length;
            while (nextSize <= index)
            {
                nextSize *= 2;
            }
            Array.Resize(ref table, nextSize);
        }
    }

    private void BindUniformBufferBase(uint bindingPoint, uint glBuffer)
    {
        int index = (int)bindingPoint;
        EnsureBufferShadowCapacity(ref _shadowUbos, index);
        ref var slot = ref _shadowUbos[index];
        if (slot.Mode == 1 && slot.GlBuffer == glBuffer)
        {
            return;
        }
        _gl.BindBufferBase(GlDispatchTable.GL_UNIFORM_BUFFER, bindingPoint, glBuffer);
        slot = new IndexedBufferShadow(glBuffer, 0, 0, 1);
    }

    private void BindUniformBufferRange(uint bindingPoint, uint glBuffer, nint offset, nint size)
    {
        int index = (int)bindingPoint;
        EnsureBufferShadowCapacity(ref _shadowUbos, index);
        ref var slot = ref _shadowUbos[index];
        if (slot.Mode == 2 && slot.GlBuffer == glBuffer && slot.Offset == offset && slot.Size == size)
        {
            return;
        }
        _gl.BindBufferRange(GlDispatchTable.GL_UNIFORM_BUFFER, bindingPoint, glBuffer, offset, size);
        slot = new IndexedBufferShadow(glBuffer, offset, size, 2);
    }

    private void BindStorageBufferBase(uint bindingPoint, uint glBuffer)
    {
        int index = (int)bindingPoint;
        EnsureBufferShadowCapacity(ref _shadowSsbos, index);
        ref var slot = ref _shadowSsbos[index];
        if (slot.Mode == 1 && slot.GlBuffer == glBuffer)
        {
            return;
        }
        _gl.BindBufferBase(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, bindingPoint, glBuffer);
        slot = new IndexedBufferShadow(glBuffer, 0, 0, 1);
    }

    private static bool IsArrayOrVolumeGlTarget(uint target) =>
        target is GlDispatchTable.GL_TEXTURE_2D_ARRAY
            or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY
            or GlDispatchTable.GL_TEXTURE_3D
            or GL_TEXTURE_2D_MULTISAMPLE_ARRAY;

    private static bool IsLayeredGlTarget(uint target) =>
        target == GlDispatchTable.GL_TEXTURE_CUBE_MAP || IsArrayOrVolumeGlTarget(target);

    private static bool CanAttachLayered(GlTextureResource tex, int mipLevel) => tex.Target switch
    {
        GlDispatchTable.GL_TEXTURE_CUBE_MAP => true,
        GlDispatchTable.GL_TEXTURE_3D => Math.Max(1, tex.Desc.Depth >> mipLevel) > 1,
        GlDispatchTable.GL_TEXTURE_2D_ARRAY
            or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY
            or GL_TEXTURE_2D_MULTISAMPLE_ARRAY => tex.Desc.ArraySize > 1,
        _ => false
    };

    private static int ResolveEffectiveSlice(GlTextureResource tex, int requestedSlice, bool isLayeredPass) =>
        requestedSlice >= 0
            ? requestedSlice
            : (IsLayeredGlTarget(tex.Target) ? (isLayeredPass ? -1 : 0) : -1);

    private void AttachFboAttachmentKey(uint attachment, FboAttachmentKey att)
    {
        if (att.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
        {
            if (att.ArraySlice >= 0)
            {
                _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment,
                    GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X + (uint)att.ArraySlice, att.GlTexture, att.MipLevel);
            }
            else
            {
                _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, att.GlTexture, att.MipLevel);
            }
        }
        else if (IsArrayOrVolumeGlTarget(att.Target))
        {
            if (att.ArraySlice >= 0)
            {
                _gl.FramebufferTextureLayer(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, att.GlTexture, att.MipLevel, att.ArraySlice);
            }
            else
            {
                _gl.FramebufferTexture(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, att.GlTexture, att.MipLevel);
            }
        }
        else
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_DRAW_FRAMEBUFFER, attachment, att.Target, att.GlTexture, att.MipLevel);
        }
    }

    private void AttachFboColorKey(uint attachment, FboAttachmentKey color) =>
        AttachFboAttachmentKey(attachment, color);

    private void AttachFboDepthKey(FboAttachmentKey depth)
    {
        uint attachment = depth.IsDepthStencil
            ? GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT
            : GlDispatchTable.GL_DEPTH_ATTACHMENT;
        AttachFboAttachmentKey(attachment, depth);
    }

    private void Attach2DOrMsaa(uint fbo, uint fboTarget, uint attachment, GlTextureResource tex, int mip, int slice)
    {
        if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY or GlDispatchTable.GL_TEXTURE_3D)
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
        bool multisample, bool hasColorTargets, byte stencilReference, bool frontCounterClockwise = true)
    {
        bool ccw = _profile.FlipClipY && !_upperLeftClipOrigin ? !frontCounterClockwise : frontCounterClockwise;
        uint frontFace = ccw ? GlDispatchTable.GL_CCW : GlDispatchTable.GL_CW;
        if (!_hasShadowFrontFace || _shadowFrontFace != frontFace)
        {
            _gl.FrontFace(frontFace);
            _hasShadowFrontFace = true;
            _shadowFrontFace = frontFace;
        }

        if (state.Cull == ShaderPreviewCull.Off)
        {
            if (!_hasShadowCull || _shadowCullEnabled)
            {
                _gl.Disable(GlDispatchTable.GL_CULL_FACE);
                _hasShadowCull = true;
                _shadowCullEnabled = false;
            }
        }
        else
        {
            if (!_hasShadowCull || !_shadowCullEnabled)
            {
                _gl.Enable(GlDispatchTable.GL_CULL_FACE);
                _hasShadowCull = true;
                _shadowCullEnabled = true;
            }
            uint cullFace = state.Cull == ShaderPreviewCull.Front ? GlDispatchTable.GL_FRONT : GlDispatchTable.GL_BACK;
            if (!_hasShadowCullFace || _shadowCullFace != cullFace)
            {
                _gl.CullFace(cullFace);
                _hasShadowCullFace = true;
                _shadowCullFace = cullFace;
            }
        }

        bool depthClamp = !state.ZClip;
        if (!_hasShadowDepthClamp || _shadowDepthClampEnabled != depthClamp)
        {
            if (depthClamp) _gl.Enable(GlDispatchTable.GL_DEPTH_CLAMP);
            else _gl.Disable(GlDispatchTable.GL_DEPTH_CLAMP);
            _hasShadowDepthClamp = true;
            _shadowDepthClampEnabled = depthClamp;
        }

        bool polyOffset = state.OffsetFactor != 0f || state.OffsetUnits != 0;
        if (polyOffset)
        {
            if (!_hasShadowPolyOffset || !_shadowPolyOffsetEnabled)
            {
                _gl.Enable(GlDispatchTable.GL_POLYGON_OFFSET_FILL);
                _hasShadowPolyOffset = true;
                _shadowPolyOffsetEnabled = true;
            }
            if (!_hasShadowPolyOffsetValues || _shadowPolyOffsetFactor != state.OffsetFactor || _shadowPolyOffsetUnits != state.OffsetUnits)
            {
                _gl.PolygonOffset(state.OffsetFactor, state.OffsetUnits);
                _hasShadowPolyOffsetValues = true;
                _shadowPolyOffsetFactor = state.OffsetFactor;
                _shadowPolyOffsetUnits = state.OffsetUnits;
            }
        }
        else if (!_hasShadowPolyOffset || _shadowPolyOffsetEnabled)
        {
            _gl.Disable(GlDispatchTable.GL_POLYGON_OFFSET_FILL);
            _hasShadowPolyOffset = true;
            _shadowPolyOffsetEnabled = false;
        }

        if (!_hasShadowMultisample || _shadowMultisampleEnabled != multisample)
        {
            if (multisample) _gl.Enable(GlDispatchTable.GL_MULTISAMPLE);
            else _gl.Disable(GlDispatchTable.GL_MULTISAMPLE);
            _hasShadowMultisample = true;
            _shadowMultisampleEnabled = multisample;
        }

        bool effectiveAlphaToCov = state.AlphaToMask && multisample && hasColorTargets;
        if (!_hasShadowAlphaToCov || _shadowAlphaToCovEnabled != effectiveAlphaToCov)
        {
            if (effectiveAlphaToCov) _gl.Enable(GlDispatchTable.GL_SAMPLE_ALPHA_TO_COVERAGE);
            else _gl.Disable(GlDispatchTable.GL_SAMPLE_ALPHA_TO_COVERAGE);
            _hasShadowAlphaToCov = true;
            _shadowAlphaToCovEnabled = effectiveAlphaToCov;
        }

        bool depthEnabled = state.ZWrite || state.ZTest != ShaderPreviewDepth.Off;
        if (!_hasShadowDepthTest || _shadowDepthTestEnabled != depthEnabled)
        {
            if (depthEnabled) _gl.Enable(GlDispatchTable.GL_DEPTH_TEST);
            else _gl.Disable(GlDispatchTable.GL_DEPTH_TEST);
            _hasShadowDepthTest = true;
            _shadowDepthTestEnabled = depthEnabled;
        }
        SetDepthMask(depthEnabled && state.ZWrite);
        if (depthEnabled)
        {
            uint depthFunc = MapDepthFunc(state.ZTest);
            if (!_hasShadowDepthFunc || _shadowDepthFunc != depthFunc)
            {
                _gl.DepthFunc(depthFunc);
                _hasShadowDepthFunc = true;
                _shadowDepthFunc = depthFunc;
            }
        }

        if (state.Stencil is { } st)
        {
            if (!_hasShadowStencilTest || !_shadowStencilEnabled)
            {
                _gl.Enable(GlDispatchTable.GL_STENCIL_TEST);
                _hasShadowStencilTest = true;
                _shadowStencilEnabled = true;
            }
            uint frontFunc = MapDepthFunc(st.Front.Function);
            if (!_hasShadowStencilFrontFunc || _shadowStencilFrontFunc != frontFunc || _shadowStencilFrontRef != stencilReference || _shadowStencilFrontReadMask != st.ReadMask)
            {
                _gl.StencilFuncSeparate(GlDispatchTable.GL_FRONT, frontFunc, stencilReference, st.ReadMask);
                _hasShadowStencilFrontFunc = true;
                _shadowStencilFrontFunc = frontFunc;
                _shadowStencilFrontRef = stencilReference;
                _shadowStencilFrontReadMask = st.ReadMask;
            }
            uint ff = MapStencilOp(st.Front.Fail);
            uint fdf = MapStencilOp(st.Front.DepthFail);
            uint fp = MapStencilOp(st.Front.Pass);
            if (!_hasShadowStencilFrontOp || _shadowStencilFrontFail != ff || _shadowStencilFrontDepthFail != fdf || _shadowStencilFrontPass != fp)
            {
                _gl.StencilOpSeparate(GlDispatchTable.GL_FRONT, ff, fdf, fp);
                _hasShadowStencilFrontOp = true;
                _shadowStencilFrontFail = ff;
                _shadowStencilFrontDepthFail = fdf;
                _shadowStencilFrontPass = fp;
            }
            uint backFunc = MapDepthFunc(st.Back.Function);
            if (!_hasShadowStencilBackFunc || _shadowStencilBackFunc != backFunc || _shadowStencilBackRef != stencilReference || _shadowStencilBackReadMask != st.ReadMask)
            {
                _gl.StencilFuncSeparate(GlDispatchTable.GL_BACK, backFunc, stencilReference, st.ReadMask);
                _hasShadowStencilBackFunc = true;
                _shadowStencilBackFunc = backFunc;
                _shadowStencilBackRef = stencilReference;
                _shadowStencilBackReadMask = st.ReadMask;
            }
            uint bf = MapStencilOp(st.Back.Fail);
            uint bdf = MapStencilOp(st.Back.DepthFail);
            uint bp = MapStencilOp(st.Back.Pass);
            if (!_hasShadowStencilBackOp || _shadowStencilBackFail != bf || _shadowStencilBackDepthFail != bdf || _shadowStencilBackPass != bp)
            {
                _gl.StencilOpSeparate(GlDispatchTable.GL_BACK, bf, bdf, bp);
                _hasShadowStencilBackOp = true;
                _shadowStencilBackFail = bf;
                _shadowStencilBackDepthFail = bdf;
                _shadowStencilBackPass = bp;
            }
            SetStencilWriteMask(st.WriteMask);
        }
        else if (!_hasShadowStencilTest || _shadowStencilEnabled)
        {
            _gl.Disable(GlDispatchTable.GL_STENCIL_TEST);
            _hasShadowStencilTest = true;
            _shadowStencilEnabled = false;
        }

        SetGlobalColorMask(state.ColorMask);

        if (state.Blend)
        {
            if (!_hasShadowGlobalBlendEnable || !_shadowAllRtsMatchGlobalBlendEnable || !_shadowGlobalBlendEnabled)
            {
                _gl.Enable(GlDispatchTable.GL_BLEND);
                _hasShadowGlobalBlendEnable = true;
                _shadowAllRtsMatchGlobalBlendEnable = true;
                _shadowGlobalBlendEnabled = true;
                Array.Fill(_shadowRtBlendEnabled, true);
            }
            uint srcRgb = MapBlendFactor(state.Source, alpha: false);
            uint dstRgb = MapBlendFactor(state.Destination, alpha: false);
            uint srcA = MapBlendFactor(state.SourceAlpha, alpha: true);
            uint dstA = MapBlendFactor(state.DestinationAlpha, alpha: true);
            if (!_hasShadowGlobalBlendFunc || !_shadowAllRtsMatchGlobalBlendFunc ||
                _shadowGlobalSrcRgb != srcRgb || _shadowGlobalDstRgb != dstRgb || _shadowGlobalSrcA != srcA || _shadowGlobalDstA != dstA)
            {
                _gl.BlendFuncSeparate(srcRgb, dstRgb, srcA, dstA);
                _hasShadowGlobalBlendFunc = true;
                _shadowAllRtsMatchGlobalBlendFunc = true;
                _shadowGlobalSrcRgb = srcRgb;
                _shadowGlobalDstRgb = dstRgb;
                _shadowGlobalSrcA = srcA;
                _shadowGlobalDstA = dstA;
                Array.Fill(_shadowRtBlendFuncValid, true);
                Array.Fill(_shadowRtSrcRgb, srcRgb);
                Array.Fill(_shadowRtDstRgb, dstRgb);
                Array.Fill(_shadowRtSrcA, srcA);
                Array.Fill(_shadowRtDstA, dstA);
            }
            uint eqRgb = MapBlendOp(state.Operation);
            uint eqA = MapBlendOp(state.AlphaOperation);
            if (!_hasShadowGlobalBlendEq || !_shadowAllRtsMatchGlobalBlendEq || _shadowGlobalEqRgb != eqRgb || _shadowGlobalEqA != eqA)
            {
                _gl.BlendEquationSeparate(eqRgb, eqA);
                _hasShadowGlobalBlendEq = true;
                _shadowAllRtsMatchGlobalBlendEq = true;
                _shadowGlobalEqRgb = eqRgb;
                _shadowGlobalEqA = eqA;
                Array.Fill(_shadowRtBlendEqValid, true);
                Array.Fill(_shadowRtEqRgb, eqRgb);
                Array.Fill(_shadowRtEqA, eqA);
            }
        }
        else if (!_hasShadowGlobalBlendEnable || !_shadowAllRtsMatchGlobalBlendEnable || _shadowGlobalBlendEnabled)
        {
            _gl.Disable(GlDispatchTable.GL_BLEND);
            _hasShadowGlobalBlendEnable = true;
            _shadowAllRtsMatchGlobalBlendEnable = true;
            _shadowGlobalBlendEnabled = false;
            Array.Fill(_shadowRtBlendEnabled, false);
        }

        if (targetBlends is { Count: > 0 } && _supportsPerTargetBlend)
        {
            int count = Math.Min(8, targetBlends.Count);
            for (int i = 0; i < count; i++)
            {
                var rt = targetBlends[i];
                byte rtMask = rt.ColorMask;
                if (_shadowRtColorMask[i] != rtMask)
                {
                    _glColorMaski((uint)i,
                        (rtMask & 1) != 0 ? (byte)1 : (byte)0,
                        (rtMask & 2) != 0 ? (byte)1 : (byte)0,
                        (rtMask & 4) != 0 ? (byte)1 : (byte)0,
                        (rtMask & 8) != 0 ? (byte)1 : (byte)0);
                    _shadowRtColorMask[i] = rtMask;
                    if (rtMask != _shadowGlobalColorMask)
                    {
                        _shadowAllRtsMatchGlobalMask = false;
                    }
                }
                if (rt.Blend)
                {
                    if (!_shadowRtBlendEnabled[i])
                    {
                        _glEnablei(GlDispatchTable.GL_BLEND, (uint)i);
                        _shadowRtBlendEnabled[i] = true;
                        if (!_shadowGlobalBlendEnabled)
                        {
                            _shadowAllRtsMatchGlobalBlendEnable = false;
                        }
                    }
                    uint srcRgb = MapBlendFactor(rt.Source, alpha: false);
                    uint dstRgb = MapBlendFactor(rt.Destination, alpha: false);
                    uint srcA = MapBlendFactor(rt.SourceAlpha, alpha: true);
                    uint dstA = MapBlendFactor(rt.DestinationAlpha, alpha: true);
                    if (!_shadowRtBlendFuncValid[i] || _shadowRtSrcRgb[i] != srcRgb || _shadowRtDstRgb[i] != dstRgb ||
                        _shadowRtSrcA[i] != srcA || _shadowRtDstA[i] != dstA)
                    {
                        _glBlendFuncSeparatei((uint)i, srcRgb, dstRgb, srcA, dstA);
                        _shadowRtBlendFuncValid[i] = true;
                        _shadowRtSrcRgb[i] = srcRgb;
                        _shadowRtDstRgb[i] = dstRgb;
                        _shadowRtSrcA[i] = srcA;
                        _shadowRtDstA[i] = dstA;
                        if (!_hasShadowGlobalBlendFunc || _shadowGlobalSrcRgb != srcRgb || _shadowGlobalDstRgb != dstRgb ||
                            _shadowGlobalSrcA != srcA || _shadowGlobalDstA != dstA)
                        {
                            _shadowAllRtsMatchGlobalBlendFunc = false;
                        }
                    }
                    uint eqRgb = MapBlendOp(rt.Operation);
                    uint eqA = MapBlendOp(rt.AlphaOperation);
                    if (!_shadowRtBlendEqValid[i] || _shadowRtEqRgb[i] != eqRgb || _shadowRtEqA[i] != eqA)
                    {
                        _glBlendEquationSeparatei((uint)i, eqRgb, eqA);
                        _shadowRtBlendEqValid[i] = true;
                        _shadowRtEqRgb[i] = eqRgb;
                        _shadowRtEqA[i] = eqA;
                        if (!_hasShadowGlobalBlendEq || _shadowGlobalEqRgb != eqRgb || _shadowGlobalEqA != eqA)
                        {
                            _shadowAllRtsMatchGlobalBlendEq = false;
                        }
                    }
                }
                else if (_shadowRtBlendEnabled[i])
                {
                    _glDisablei(GlDispatchTable.GL_BLEND, (uint)i);
                    _shadowRtBlendEnabled[i] = false;
                    if (_shadowGlobalBlendEnabled)
                    {
                        _shadowAllRtsMatchGlobalBlendEnable = false;
                    }
                }
            }
        }
    }

    private struct TextureUnitShadow
    {
        public uint LastTarget;
        public uint LastTexture;
        public uint Sampler;
        public bool HasSampler;
    }

    private readonly record struct IndexedBufferShadow(uint GlBuffer, nint Offset, nint Size, byte Mode);

    private readonly record struct FboAttachmentKey(
        uint GlTexture,
        uint Target,
        int ArraySlice,
        int MipLevel,
        bool IsDepthStencil);

    private readonly struct FboCacheKey : IEquatable<FboCacheKey>
    {
        public readonly FboAttachmentKey C0, C1, C2, C3, C4, C5, C6, C7;
        public readonly FboAttachmentKey Depth;
        public readonly int ColorCount;
        public readonly bool HasDepth;

        public FboCacheKey(
            FboAttachmentKey c0, FboAttachmentKey c1, FboAttachmentKey c2, FboAttachmentKey c3,
            FboAttachmentKey c4, FboAttachmentKey c5, FboAttachmentKey c6, FboAttachmentKey c7,
            FboAttachmentKey depth, int colorCount, bool hasDepth)
        {
            C0 = c0; C1 = c1; C2 = c2; C3 = c3;
            C4 = c4; C5 = c5; C6 = c6; C7 = c7;
            Depth = depth;
            ColorCount = colorCount;
            HasDepth = hasDepth;
        }

        public static FboCacheKey CreateColorOnly(GlTextureResource tex, int arraySlice, int mipLevel)
        {
            bool isLayered = arraySlice < 0 && CanAttachLayered(tex, mipLevel);
            int effectiveSlice = ResolveEffectiveSlice(tex, arraySlice, isLayered);
            var c0 = new FboAttachmentKey(tex.GlTexture, tex.Target, effectiveSlice, mipLevel, IsDepthStencil: false);
            return new FboCacheKey(c0, default, default, default, default, default, default, default, default, colorCount: 1, hasDepth: false);
        }

        public static FboCacheKey CreateDepthOnly(GlTextureResource tex)
        {
            bool isLayered = CanAttachLayered(tex, mipLevel: 0);
            int effectiveSlice = ResolveEffectiveSlice(tex, requestedSlice: -1, isLayered);
            var depth = new FboAttachmentKey(tex.GlTexture, tex.Target, effectiveSlice, 0,
                IsDepthStencil: IsDepthStencilTexture(tex));
            return new FboCacheKey(default, default, default, default, default, default, default, default, depth, colorCount: 0, hasDepth: true);
        }

        public FboAttachmentKey GetColor(int index) => index switch
        {
            0 => C0, 1 => C1, 2 => C2, 3 => C3,
            4 => C4, 5 => C5, 6 => C6, 7 => C7,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public bool Equals(FboCacheKey other) =>
            ColorCount == other.ColorCount &&
            HasDepth == other.HasDepth &&
            Depth.Equals(other.Depth) &&
            C0.Equals(other.C0) && C1.Equals(other.C1) && C2.Equals(other.C2) && C3.Equals(other.C3) &&
            C4.Equals(other.C4) && C5.Equals(other.C5) && C6.Equals(other.C6) && C7.Equals(other.C7);

        public override bool Equals(object? obj) => obj is FboCacheKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(ColorCount);
            hash.Add(HasDepth);
            if (HasDepth) hash.Add(Depth);
            for (int i = 0; i < ColorCount; i++)
            {
                hash.Add(GetColor(i));
            }
            return hash.ToHashCode();
        }
    }

    private struct FboCacheKeyBuilder
    {
        private FboAttachmentKey _c0, _c1, _c2, _c3, _c4, _c5, _c6, _c7;
        private FboAttachmentKey _depth;
        private int _colorCount;
        private bool _hasDepth;
        private bool _hasNonLayeredAttachment;

        public void SetColor(int index, GlTextureResource tex, int arraySlice, int mipLevel)
        {
            if (arraySlice >= 0 || !CanAttachLayered(tex, mipLevel))
            {
                _hasNonLayeredAttachment = true;
            }
            var att = new FboAttachmentKey(tex.GlTexture, tex.Target, arraySlice, mipLevel, IsDepthStencil: false);
            switch (index)
            {
                case 0: _c0 = att; break;
                case 1: _c1 = att; break;
                case 2: _c2 = att; break;
                case 3: _c3 = att; break;
                case 4: _c4 = att; break;
                case 5: _c5 = att; break;
                case 6: _c6 = att; break;
                case 7: _c7 = att; break;
                default: throw new ArgumentOutOfRangeException(nameof(index));
            }
            if (index + 1 > _colorCount) _colorCount = index + 1;
        }

        public void SetDepth(GlTextureResource tex)
        {
            if (!CanAttachLayered(tex, mipLevel: 0))
            {
                _hasNonLayeredAttachment = true;
            }
            _depth = new FboAttachmentKey(tex.GlTexture, tex.Target, -1, 0,
                IsDepthStencil: IsDepthStencilTexture(tex));
            _hasDepth = true;
        }

        private static FboAttachmentKey ResolveBuiltAttachment(FboAttachmentKey att, bool isLayeredPass) =>
            att.GlTexture != 0 && att.ArraySlice < 0 && IsLayeredGlTarget(att.Target)
                ? att with { ArraySlice = isLayeredPass ? -1 : 0 }
                : att;

        public FboCacheKey Build()
        {
            bool isLayeredPass = !_hasNonLayeredAttachment && (_colorCount > 0 || _hasDepth);
            return new(
                ResolveBuiltAttachment(_c0, isLayeredPass),
                ResolveBuiltAttachment(_c1, isLayeredPass),
                ResolveBuiltAttachment(_c2, isLayeredPass),
                ResolveBuiltAttachment(_c3, isLayeredPass),
                ResolveBuiltAttachment(_c4, isLayeredPass),
                ResolveBuiltAttachment(_c5, isLayeredPass),
                ResolveBuiltAttachment(_c6, isLayeredPass),
                ResolveBuiltAttachment(_c7, isLayeredPass),
                _hasDepth ? ResolveBuiltAttachment(_depth, isLayeredPass) : default,
                _colorCount,
                _hasDepth);
        }
    }

    [Flags]
    private enum GlBindingDirtyFlags : byte
    {
        None = 0,
        Uniforms = 1 << 0,
        Samplers = 1 << 1,
        Storage = 1 << 2,
        VertexStreams = 1 << 3,
        Pipeline = 1 << 4,
        All = Uniforms | Samplers | Storage | VertexStreams | Pipeline
    }

    private readonly record struct VaoStreamKey(uint GlBuffer, int Stride, int Offset);

    private readonly struct VaoCacheKey : IEquatable<VaoCacheKey>
    {
        public readonly uint PipelineVao;
        public readonly uint IndexBuffer;
        public readonly VaoStreamKey S0, S1, S2, S3, S4, S5, S6, S7;

        public VaoCacheKey(
            uint pipelineVao, uint indexBuffer,
            VaoStreamKey s0, VaoStreamKey s1, VaoStreamKey s2, VaoStreamKey s3,
            VaoStreamKey s4, VaoStreamKey s5, VaoStreamKey s6, VaoStreamKey s7)
        {
            PipelineVao = pipelineVao;
            IndexBuffer = indexBuffer;
            S0 = s0; S1 = s1; S2 = s2; S3 = s3;
            S4 = s4; S5 = s5; S6 = s6; S7 = s7;
        }

        public VaoStreamKey GetStream(int index) => index switch
        {
            0 => S0, 1 => S1, 2 => S2, 3 => S3,
            4 => S4, 5 => S5, 6 => S6, 7 => S7,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public bool Equals(VaoCacheKey other) =>
            PipelineVao == other.PipelineVao &&
            IndexBuffer == other.IndexBuffer &&
            S0.Equals(other.S0) && S1.Equals(other.S1) && S2.Equals(other.S2) && S3.Equals(other.S3) &&
            S4.Equals(other.S4) && S5.Equals(other.S5) && S6.Equals(other.S6) && S7.Equals(other.S7);

        public override bool Equals(object? obj) => obj is VaoCacheKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(PipelineVao);
            hash.Add(IndexBuffer);
            hash.Add(S0); hash.Add(S1); hash.Add(S2); hash.Add(S3);
            hash.Add(S4); hash.Add(S5); hash.Add(S6); hash.Add(S7);
            return hash.ToHashCode();
        }
    }

    private struct VaoCacheKeyBuilder(uint pipelineVao, uint indexBuffer)
    {
        private VaoStreamKey _s0, _s1, _s2, _s3, _s4, _s5, _s6, _s7;

        public void SetStream(int index, uint glBuffer, int stride, int offset)
        {
            var stream = new VaoStreamKey(glBuffer, stride, offset);
            switch (index)
            {
                case 0: _s0 = stream; break;
                case 1: _s1 = stream; break;
                case 2: _s2 = stream; break;
                case 3: _s3 = stream; break;
                case 4: _s4 = stream; break;
                case 5: _s5 = stream; break;
                case 6: _s6 = stream; break;
                case 7: _s7 = stream; break;
                default: throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public VaoCacheKey Build() => new(pipelineVao, indexBuffer, _s0, _s1, _s2, _s3, _s4, _s5, _s6, _s7);
    }

    private sealed class CpuComputeFallbackScratch
    {
        public readonly Dictionary<int, byte[]> ConstantBuffers = new();
        public readonly Dictionary<int, DxbcComputeTextureData> InputTextures = new();
        public readonly Dictionary<int, DxbcComputeSamplerState> Samplers = new();
        public readonly Dictionary<int, DxbcComputeBufferData> InputBuffers = new();
        public readonly Dictionary<int, DxbcComputeBufferData> OutputBuffers = new();
        public readonly Dictionary<int, DxbcComputeTextureData> OutputTextures = new();
        public readonly Dictionary<int, byte[]> CbSlices = new();
        public readonly Dictionary<int, byte[]> InBufferData = new();
        public readonly Dictionary<int, byte[]> OutBufferData = new();
        public readonly Dictionary<int, byte[]> OutBufferSnapshots = new();
        public readonly Dictionary<int, byte[]> InTexturePixels = new();
        public readonly Dictionary<int, byte[]> OutTexturePixels = new();
        public readonly Dictionary<int, byte[]> OutTextureSnapshots = new();
        public readonly DxbcComputeResourceBindings Bindings;

        public CpuComputeFallbackScratch()
        {
            Bindings = new DxbcComputeResourceBindings
            {
                ConstantBuffers = ConstantBuffers,
                InputTextures = InputTextures,
                Samplers = Samplers,
                InputBuffers = InputBuffers,
                OutputBuffers = OutputBuffers,
                OutputTextures = OutputTextures
            };
        }

        public byte[] GetOrResizeBuffer(Dictionary<int, byte[]> cache, int slot, int exactByteSize) =>
            GetOrResize(cache, slot, exactByteSize);

        public static byte[] GetOrResize(Dictionary<int, byte[]> cache, int slot, int exactByteSize)
        {
            if (cache.TryGetValue(slot, out var existing) && existing.Length == exactByteSize)
            {
                return existing;
            }
            var allocated = new byte[exactByteSize];
            cache[slot] = allocated;
            return allocated;
        }

        public void ClearBindings()
        {
            ConstantBuffers.Clear();
            InputTextures.Clear();
            Samplers.Clear();
            InputBuffers.Clear();
            OutputBuffers.Clear();
            OutputTextures.Clear();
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
