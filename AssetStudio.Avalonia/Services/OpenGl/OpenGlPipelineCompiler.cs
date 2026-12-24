using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Caching;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe class OpenGlPipelineCompiler(
    GlDispatchTable _gl, OpenGlContextCapabilities _caps, GlslTargetProfile _profile,
    OpenGlResourceTable resources, bool supportsAppend,
    ShaderContentDigest programBinaryStampDigest,
    bool useProgramBinaryDiskCache = true)
{
    private readonly bool _useProgramBinaryDiskCache = _gl.SupportsProgramBinary && useProgramBinaryDiskCache;
    private readonly ShaderContentDigest _profileDigest = DxbcProgramCache.ComputeProfileDigest(_profile);
    private readonly Dictionary<GlGraphicsProgramCacheKey, GlCachedGraphicsProgram> _graphicsProgramCache = new();
    private readonly Dictionary<GlComputeVariantKey, GlCompiledComputeVariant> _computeProgramCache = new();
    private long _cachedProgramBytes;
    private long _programsCompiled;
    private long _programCacheHits;
    private long _programBinaryDiskHits;
    private long _programBinaryDiskMisses;
    private long _glslTranslations;
    private long _glslCacheHits;
    private long _glslDiskHits;

    internal bool UsesProgramBinaryDiskCache => _useProgramBinaryDiskCache;
    internal long CachedProgramBytes => _cachedProgramBytes;
    internal int CachedGraphicsProgramCount => _graphicsProgramCache.Count;
    internal int CachedComputeProgramCount => _computeProgramCache.Count;
    internal long ProgramsCompiled => _programsCompiled;
    internal long ProgramCacheHits => _programCacheHits;
    internal long ProgramBinaryDiskHits => _programBinaryDiskHits;
    internal long ProgramBinaryDiskMisses => _programBinaryDiskMisses;
    internal long GlslTranslations => _glslTranslations;
    internal long GlslCacheHits => _glslCacheHits;
    internal long GlslDiskHits => _glslDiskHits;

    internal static bool ShouldUseProgramBinaryDiskCache(string? vendor, bool? explicitOverride = null)
    {
        if (explicitOverride.HasValue)
        {
            return explicitOverride.Value;
        }

        // AMD Windows WGL triggers synchronous ISA recompilation on first draw for loaded program binaries,
        // so Windows AMD/ATI contexts stay on disk-cached GLSL and the native driver cache unless overridden.
        // Match whole vendor tokens so strings such as "NVIDIA Corporation" or "Microsoft Corporation" do not match "ati".
        if (OperatingSystem.IsWindows() &&
            !string.IsNullOrEmpty(vendor) &&
            (ContainsVendorToken(vendor, "ATI") ||
             ContainsVendorToken(vendor, "AMD") ||
             vendor.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private static bool ContainsVendorToken(string value, string token)
    {
        int startIndex = 0;
        while (startIndex <= value.Length - token.Length)
        {
            int index = value.IndexOf(token, startIndex, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            bool leftBoundary = index == 0 || !char.IsAsciiLetter(value[index - 1]);
            int end = index + token.Length;
            bool rightBoundary = end == value.Length || !char.IsAsciiLetter(value[end]);
            if (leftBoundary && rightBoundary)
            {
                return true;
            }

            startIndex = index + 1;
        }

        return false;
    }

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) =>
        CreateGraphicsPipeline(desc, ShaderArtifactShareHub.Default, out _);

    internal GpuGraphicsPipelineHandle CreateGraphicsPipeline(
        PreviewGraphicsPipelineDesc desc,
        IShaderArtifactShareHub shareHub,
        out bool programBindingsInitialized)
    {
        ArgumentNullException.ThrowIfNull(desc);
        ArgumentNullException.ThrowIfNull(shareHub);
        programBindingsInitialized = false;
        if (desc.IsBokehCollect && !supportsAppend)
        {
            throw new NotSupportedException("Bokeh point collection requires OpenGL 4.3+ shader storage buffer support.");
        }
        if ((desc.Hull != null || desc.Domain != null) && !_caps.SupportsTessellation)
        {
            throw new NotSupportedException("This OpenGL context does not support tessellation shaders (OpenGL 4.0+ required).");
        }

        var vsDigest = ShaderContentDigest.Compute(desc.Vertex.Bytecode);
        var psDigest = desc.Fragment != null ? ShaderContentDigest.Compute(desc.Fragment.Bytecode) : ShaderContentDigest.Zero;
        var gsDigest = desc.Geometry != null ? ShaderContentDigest.Compute(desc.Geometry.Bytecode) : ShaderContentDigest.Zero;
        var hsDigest = desc.Hull != null ? ShaderContentDigest.Compute(desc.Hull.Bytecode) : ShaderContentDigest.Zero;
        var dsDigest = desc.Domain != null ? ShaderContentDigest.Compute(desc.Domain.Bytecode) : ShaderContentDigest.Zero;

        ShaderContentDigest sharedTexturesDigest = ShaderContentDigest.Zero;
        if (desc.Fragment != null && desc.Fragment.SharedTextures != null)
        {
            var psProgram = DxbcProgramCache.GetOrParse(shareHub, desc.Fragment.Bytecode, psDigest);
            sharedTexturesDigest = desc.Fragment.SharedTextures.ComputeDigest(psProgram.Resources, psProgram.Instructions);
        }

        var cacheKey = new GlGraphicsProgramCacheKey(
            VertexDigest: vsDigest,
            FragmentDigest: psDigest,
            GeometryDigest: gsDigest,
            HullDigest: hsDigest,
            DomainDigest: dsDigest,
            ProfileDigest: _profileDigest,
            ForceLayerArrayOutput: desc.OutputArraySize > 1,
            HasAppendBuffer: desc.IsBokehCollect,
            SharedFragmentTexturesDigest: sharedTexturesDigest,
            TranslatorVersion: DxbcToGlslTranslator.DxbcToGlslTranslatorVersion);

        long start = Stopwatch.GetTimestamp();
        if (!_graphicsProgramCache.TryGetValue(cacheKey, out var cached))
        {
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);
            cached = BuildAndCacheGraphicsProgram(desc, cacheKey, shareHub, out programBindingsInitialized);
        }
        else
        {
            _programCacheHits++;
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
            shareHub.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
        }

        uint vao = 0;
        try
        {
            var resolvedAttrs = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
            var attributeBindings = BuildVertexAttributeBindings(cached.Translated.VertexInputs, resolvedAttrs);
            vao = _gl.GenVertexArray();
            _gl.CheckError("CreateGraphicsPipeline");

            int id = resources.NextId();
            resources.Add(id, new GlGraphicsPipelineResource(
                Program: 0u,
                Vao: vao,
                Desc: desc,
                Translated: cached.Translated,
                VertexAttributes: attributeBindings,
                Bindless: cached.Bindless,
                ProgramBytes: cached.ProgramBytes,
                SharedProgram: cached.Program));
            return new GpuGraphicsPipelineHandle(id);
        }
        catch
        {
            if (vao != 0) _gl.DeleteVertexArray(vao);
            throw;
        }
    }

    private GlCachedGraphicsProgram BuildAndCacheGraphicsProgram(
        PreviewGraphicsPipelineDesc desc,
        GlGraphicsProgramCacheKey cacheKey,
        IShaderArtifactShareHub shareHub,
        out bool programBindingsInitialized)
    {
        programBindingsInitialized = false;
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

        TranslatedGraphicsProgram translated = DxbcToGlslTranslator.TranslateGraphics(
            request,
            shareHub,
            out bool glslHit,
            out bool glslDiskHit,
            out _);
        if (glslHit) _glslCacheHits++;
        else if (glslDiskHit) _glslDiskHits++;
        else _glslTranslations++;

        long fallbackSourceBytes =
            Encoding.UTF8.GetByteCount(translated.Vertex.GlslSource) +
            (translated.TessControl != null ? Encoding.UTF8.GetByteCount(translated.TessControl.GlslSource) : 0L) +
            (translated.TessEvaluation != null ? Encoding.UTF8.GetByteCount(translated.TessEvaluation.GlslSource) : 0L) +
            (translated.Geometry != null ? Encoding.UTF8.GetByteCount(translated.Geometry.GlslSource) : 0L) +
            (translated.Fragment != null ? Encoding.UTF8.GetByteCount(translated.Fragment.GlslSource) : 0L);

        ShaderContentDigest binaryKeyDigest = default;
        uint program = 0;
        bool loadedFromBinary = false;
        long pipelineStart = Stopwatch.GetTimestamp();

        if (_useProgramBinaryDiskCache)
        {
            binaryKeyDigest = ComputeProgramBinaryDiskKey(cacheKey.ComputeKeyDigest());
            if (shareHub.TryReadDiskArtifact(ShaderDiskArtifactKind.OpenGlProgramBinary, binaryKeyDigest, programBinaryStampDigest, out byte[] binaryPayload))
            {
                program = _gl.TryLoadProgramBinary(binaryPayload);
                if (program != 0)
                {
                    loadedFromBinary = true;
                    _programBinaryDiskHits++;
                }
                else
                {
                    shareHub.TryDeleteDiskArtifact(ShaderDiskArtifactKind.OpenGlProgramBinary, binaryKeyDigest);
                    shareHub.Telemetry.RecordDiskInvalidation();
                    _programBinaryDiskMisses++;
                }
            }
            else
            {
                _programBinaryDiskMisses++;
            }
        }

        var compiledShaders = new List<uint>(5);
        try
        {
            if (program == 0)
            {
                shareHub.Telemetry.RecordUiThreadCheck();
                long compileStart = Stopwatch.GetTimestamp();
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

                program = _gl.LinkProgramStages(CollectionsMarshal.AsSpan(compiledShaders), retrievableBinary: _useProgramBinaryDiskCache);
                _programsCompiled++;
                long compileElapsed = Stopwatch.GetTimestamp() - compileStart;
                CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: (compileElapsed * 1000.0) / Stopwatch.Frequency);
                shareHub.Telemetry.RecordStage(ShaderPipelineStage.ShaderCompilation, compileElapsed);
            }

            programBindingsInitialized = true;
            var bindless = ConfigureProgramBindings(program, translated.UniformBuffers, translated.CombinedSamplers, translated.StorageBuffers);
            long programBytes = _gl.MeasureProgramBytes(program, fallbackSourceBytes);

            if (!loadedFromBinary && _useProgramBinaryDiskCache)
            {
                byte[]? extracted = _gl.TryExtractProgramBinary(program);
                if (extracted != null)
                {
                    shareHub.QueueWriteDiskArtifact(ShaderDiskArtifactKind.OpenGlProgramBinary, binaryKeyDigest, programBinaryStampDigest, extracted);
                }
            }

            var cached = new GlCachedGraphicsProgram(program, translated, bindless, programBytes);
            _graphicsProgramCache.Add(cacheKey, cached);
            long addedBytes = Math.Max(0L, programBytes);
            _cachedProgramBytes = OpenGlMemoryMath.SaturatingAdd(_cachedProgramBytes, addedBytes);
            if (addedBytes > 0L)
            {
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: addedBytes);
            }
            shareHub.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - pipelineStart,
                diskHit: loadedFromBinary);
            return cached;
        }
        catch
        {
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

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) =>
        CreateComputePipeline(desc, ShaderArtifactShareHub.Default);

    internal GpuComputePipelineHandle CreateComputePipeline(
        PreviewComputePipelineDesc desc,
        IShaderArtifactShareHub shareHub)
    {
        ArgumentNullException.ThrowIfNull(desc);
        ArgumentNullException.ThrowIfNull(shareHub);
        var computeDigest = ShaderContentDigest.Compute(desc.Kernel.Stage.Bytecode);
        DxbcProgram parsed = DxbcProgramCache.GetOrParse(shareHub, desc.Kernel.Stage.Bytecode, computeDigest);
        int id = resources.NextId();
        resources.Add(id, new GlComputePipelineResource(desc, parsed, computeDigest));
        return new GpuComputePipelineHandle(id);
    }

    internal BindlessUniform[]? ConfigureProgramBindings(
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
        try
        {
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
        }
        finally
        {
            _gl.UseProgram(0);
        }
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

    internal GlCompiledComputeVariant ResolveComputeVariant(
        GlComputePipelineResource pipeline,
        Dictionary<int, GpuTextureHandle> outputs,
        IShaderArtifactShareHub shareHub,
        out bool programBindingsInitialized)
    {
        ArgumentNullException.ThrowIfNull(shareHub);
        programBindingsInitialized = false;
        long start = Stopwatch.GetTimestamp();

        // A dispatch usually keeps its UAV layout. No digest, sorting,
        // dictionary allocation or compilation is needed on a cache hit.
        if (pipeline.LastVariant is { } last && Matches(last, outputs))
        {
            _programCacheHits++;
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
            shareHub.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return last;
        }

        var uavFormats = new Dictionary<int, DxbcImageFormat>(outputs.Count);
        foreach (var (slot, handle) in outputs)
            uavFormats.Add(slot, OpenGlConversions.MapToDxbcImageFormat(resources.GetTexture(handle).Desc.Format));

        var uavDigest = DxbcProgramCache.ComputeUavTextureFormatsDigest(uavFormats);
        var variantKey = new GlComputeVariantKey(
            ComputeDigest: pipeline.ComputeDigest,
            UavTextureFormatsDigest: uavDigest,
            ProfileDigest: _profileDigest,
            TranslatorVersion: DxbcToGlslTranslator.DxbcToGlslTranslatorVersion);

        if (_computeProgramCache.TryGetValue(variantKey, out var cached))
        {
            pipeline.LastVariant = cached;
            _programCacheHits++;
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
            shareHub.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return cached;
        }

        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);

        var translated = DxbcToGlslTranslator.TranslateCompute(
            new DxbcComputeTranslationRequest(pipeline.Desc.Kernel.Stage.Bytecode, _profile, uavFormats),
            shareHub,
            out bool glslHit,
            out bool glslDiskHit,
            out _);
        if (glslHit) _glslCacheHits++;
        else if (glslDiskHit) _glslDiskHits++;
        else _glslTranslations++;

        long fallbackSourceBytes = Encoding.UTF8.GetByteCount(translated.Compute.GlslSource);
        ShaderContentDigest binaryKeyDigest = default;
        uint program = 0;
        bool loadedFromBinary = false;
        long pipelineStart = Stopwatch.GetTimestamp();

        if (_useProgramBinaryDiskCache)
        {
            binaryKeyDigest = ComputeProgramBinaryDiskKey(variantKey.ComputeKeyDigest());
            if (shareHub.TryReadDiskArtifact(ShaderDiskArtifactKind.OpenGlProgramBinary, binaryKeyDigest, programBinaryStampDigest, out byte[] binaryPayload))
            {
                program = _gl.TryLoadProgramBinary(binaryPayload);
                if (program != 0)
                {
                    loadedFromBinary = true;
                    _programBinaryDiskHits++;
                }
                else
                {
                    shareHub.TryDeleteDiskArtifact(ShaderDiskArtifactKind.OpenGlProgramBinary, binaryKeyDigest);
                    shareHub.Telemetry.RecordDiskInvalidation();
                    _programBinaryDiskMisses++;
                }
            }
            else
            {
                _programBinaryDiskMisses++;
            }
        }

        uint shader = 0;
        try
        {
            if (program == 0)
            {
                shareHub.Telemetry.RecordUiThreadCheck();
                long compileStart = Stopwatch.GetTimestamp();
                shader = _gl.CompileShaderStage(GlDispatchTable.GL_COMPUTE_SHADER, translated.Compute.GlslSource);
                Span<uint> stages = stackalloc uint[] { shader };
                program = _gl.LinkProgramStages(stages, retrievableBinary: _useProgramBinaryDiskCache);
                _programsCompiled++;
                long compileElapsed = Stopwatch.GetTimestamp() - compileStart;
                CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: (compileElapsed * 1000.0) / Stopwatch.Frequency);
                shareHub.Telemetry.RecordStage(ShaderPipelineStage.ShaderCompilation, compileElapsed);
            }

            programBindingsInitialized = true;
            ConfigureProgramBindings(program, translated.UniformBuffers, translated.CombinedSamplers, translated.StorageBuffers);
            long programBytes = _gl.MeasureProgramBytes(program, fallbackSourceBytes);

            if (!loadedFromBinary && _useProgramBinaryDiskCache)
            {
                byte[]? extracted = _gl.TryExtractProgramBinary(program);
                if (extracted != null)
                {
                    shareHub.QueueWriteDiskArtifact(ShaderDiskArtifactKind.OpenGlProgramBinary, binaryKeyDigest, programBinaryStampDigest, extracted);
                }
            }

            var compiled = new GlCompiledComputeVariant(
                Program: 0u,
                Translated: translated,
                OutputFormats: uavFormats,
                ProgramBytes: programBytes,
                SharedProgram: program);
            _computeProgramCache.Add(variantKey, compiled);
            long addedBytes = Math.Max(0L, programBytes);
            _cachedProgramBytes = OpenGlMemoryMath.SaturatingAdd(_cachedProgramBytes, addedBytes);
            if (addedBytes > 0L)
            {
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: addedBytes);
            }
            pipeline.LastVariant = compiled;
            shareHub.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - pipelineStart,
                diskHit: loadedFromBinary);
            return compiled;
        }
        catch
        {
            if (program != 0) _gl.DeleteProgram(program);
            throw;
        }
        finally
        {
            if (shader != 0) _gl.DeleteShader(shader);
        }
    }

    internal void DisposePrograms()
    {
        try
        {
            foreach (var cached in _graphicsProgramCache.Values)
            {
                if (cached.Program != 0)
                {
                    try { _gl.DeleteProgram(cached.Program); } catch { }
                }
            }
            foreach (var variant in _computeProgramCache.Values)
            {
                if (variant.SharedProgram != 0)
                {
                    try { _gl.DeleteProgram(variant.SharedProgram); } catch { }
                }
            }
        }
        finally
        {
            ClearWithoutContext();
        }
    }

    internal void ClearWithoutContext()
    {
        long previousBytes = _cachedProgramBytes;
        _graphicsProgramCache.Clear();
        _computeProgramCache.Clear();
        _cachedProgramBytes = 0L;
        if (previousBytes > 0L)
        {
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: -previousBytes);
        }
    }

    private ShaderContentDigest ComputeProgramBinaryDiskKey(ShaderContentDigest programKeyDigest)
    {
        Span<ShaderContentDigest> parts = [programKeyDigest, programBinaryStampDigest];
        return ShaderContentDigest.ComputeCombined(parts);
    }

    private bool Matches(GlCompiledComputeVariant variant, Dictionary<int, GpuTextureHandle> outputs)
    {
        if (variant.OutputFormats.Count != outputs.Count) return false;
        foreach (var (slot, handle) in outputs)
        {
            if (!variant.OutputFormats.TryGetValue(slot, out var expected) ||
                expected != OpenGlConversions.MapToDxbcImageFormat(resources.GetTexture(handle).Desc.Format))
                return false;
        }
        return true;
    }
}
