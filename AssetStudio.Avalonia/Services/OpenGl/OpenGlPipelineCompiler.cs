using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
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
        out bool programBindingsInitialized, OpenGlSourceBindings? generated = null)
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

        var vsDigest = IsNativeGlsl(desc.Vertex, desc.NativeVertex)
            ? ShaderContentDigest.Compute(desc.NativeVertex!.Bytecode)
            : ShaderContentDigest.Compute(desc.Vertex.Bytecode);
        var psDigest = IsNativeGlsl(desc.Fragment, desc.NativeFragment)
            ? ShaderContentDigest.Compute(desc.NativeFragment!.Bytecode)
            : (desc.Fragment != null ? ShaderContentDigest.Compute(desc.Fragment.Bytecode) : ShaderContentDigest.Zero);
        var gsDigest = IsNativeGlsl(desc.Geometry, desc.NativeGeometry)
            ? ShaderContentDigest.Compute(desc.NativeGeometry!.Bytecode)
            : (desc.Geometry != null ? ShaderContentDigest.Compute(desc.Geometry.Bytecode) : ShaderContentDigest.Zero);
        var hsDigest = IsNativeGlsl(desc.Hull, desc.NativeHull)
            ? ShaderContentDigest.Compute(desc.NativeHull!.Bytecode)
            : (desc.Hull != null ? ShaderContentDigest.Compute(desc.Hull.Bytecode) : ShaderContentDigest.Zero);
        var dsDigest = IsNativeGlsl(desc.Domain, desc.NativeDomain)
            ? ShaderContentDigest.Compute(desc.NativeDomain!.Bytecode)
            : (desc.Domain != null ? ShaderContentDigest.Compute(desc.Domain.Bytecode) : ShaderContentDigest.Zero);

        bool hasNativeGlsl = IsNativeGlsl(desc.Vertex, desc.NativeVertex)
            || IsNativeGlsl(desc.Fragment, desc.NativeFragment)
            || IsNativeGlsl(desc.Geometry, desc.NativeGeometry)
            || IsNativeGlsl(desc.Hull, desc.NativeHull)
            || IsNativeGlsl(desc.Domain, desc.NativeDomain);

        ShaderContentDigest sharedTexturesDigest = generated?.Digest ?? ShaderContentDigest.Zero;
        if (!hasNativeGlsl && desc.Fragment != null && desc.Fragment.SharedTextures != null)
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
            TranslatorVersion: hasNativeGlsl
                ? generated != null ? OpenGlSpirvSource.Version : "native-glsl-v1"
                : DxbcToGlslTranslator.DxbcToGlslTranslatorVersion);

        long start = Stopwatch.GetTimestamp();
        if (!_graphicsProgramCache.TryGetValue(cacheKey, out var cached))
        {
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);
            cached = BuildAndCacheGraphicsProgram(desc, cacheKey, shareHub, out programBindingsInitialized, generated);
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
            var attributeBindings = generated != null || hasNativeGlsl && PreviewSpirv.IsModule(desc.Vertex.Bytecode)
                ? BuildSpirvAttributeBindings(resolvedAttrs)
                : BuildVertexAttributeBindings(cached.Translated.VertexInputs, resolvedAttrs);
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
                SharedProgram: cached.Program)
            {
                Generated = generated != null,
                Direct3DClipCoordinates = generated?.Direct3DClipCoordinates == true
            });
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
        out bool programBindingsInitialized, OpenGlSourceBindings? generated)
    {
        programBindingsInitialized = false;
        TranslatedGraphicsProgram translated;
        bool hasNativeGlsl = IsNativeGlsl(desc.Vertex, desc.NativeVertex)
            || IsNativeGlsl(desc.Fragment, desc.NativeFragment)
            || IsNativeGlsl(desc.Geometry, desc.NativeGeometry)
            || IsNativeGlsl(desc.Hull, desc.NativeHull)
            || IsNativeGlsl(desc.Domain, desc.NativeDomain);

        if (hasNativeGlsl)
        {
            translated = BuildNativeGlslGraphicsProgram(desc);
            if (generated != null)
                translated = generated.Apply(translated);
        }
        else
        {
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

            translated = DxbcToGlslTranslator.TranslateGraphics(
                request,
                shareHub,
                out bool glslHit,
                out bool glslDiskHit,
                out _);
            if (glslHit) _glslCacheHits++;
            else if (glslDiskHit) _glslDiskHits++;
            else _glslTranslations++;
        }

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
                AssetStudio.Shaders.SpirV.ShaderTiming.Mark("compile.begin");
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

                AssetStudio.Shaders.SpirV.ShaderTiming.Mark("compile.end");
                AssetStudio.Shaders.SpirV.ShaderTiming.Mark("link.begin");
                program = _gl.LinkProgramStages(CollectionsMarshal.AsSpan(compiledShaders), retrievableBinary: _useProgramBinaryDiskCache);
                AssetStudio.Shaders.SpirV.ShaderTiming.Mark("link.end");
                _programsCompiled++;
                long compileElapsed = Stopwatch.GetTimestamp() - compileStart;
                CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: (compileElapsed * 1000.0) / Stopwatch.Frequency);
                shareHub.Telemetry.RecordStage(ShaderPipelineStage.ShaderCompilation, compileElapsed);
            }

            programBindingsInitialized = true;
            var bindless = ConfigureProgramBindings(program, translated.UniformBuffers, translated.CombinedSamplers, translated.StorageBuffers, generated != null);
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
        IShaderArtifactShareHub shareHub, OpenGlSourceBindings? generated = null)
    {
        ArgumentNullException.ThrowIfNull(desc);
        ArgumentNullException.ThrowIfNull(shareHub);
        if (desc.NativeCompute is { IrFormat: PreviewShaderIrFormat.GlslCore or PreviewShaderIrFormat.GlslEs } nativeCs)
        {
            var nativeDigest = generated?.Digest ?? ShaderContentDigest.Compute(nativeCs.Bytecode);
            int nativeId = resources.NextId();
            resources.Add(nativeId, new GlComputePipelineResource(desc, parsedProgram: null!, nativeDigest) { Generated = generated });
            return new GpuComputePipelineHandle(nativeId);
        }
        var computeDigest = ShaderContentDigest.Compute(desc.Kernel.Stage.Bytecode);
        DxbcProgram parsed = DxbcProgramCache.GetOrParse(shareHub, desc.Kernel.Stage.Bytecode, computeDigest);
        int id = resources.NextId();
        resources.Add(id, new GlComputePipelineResource(desc, parsed, computeDigest));
        return new GpuComputePipelineHandle(id);
    }

    private static bool IsNativeGlsl(ShaderPreviewStage? _, PreviewNativeShaderStage? native) =>
        native is { IrFormat: PreviewShaderIrFormat.GlslCore or PreviewShaderIrFormat.GlslEs };

    private TranslatedGraphicsProgram BuildNativeGlslGraphicsProgram(PreviewGraphicsPipelineDesc desc)
    {
        static TranslatedGlslStage RequireGlslStage(PreviewNativeShaderStage? native, DxbcShaderStage stage)
        {
            if (native is not { IrFormat: PreviewShaderIrFormat.GlslCore or PreviewShaderIrFormat.GlslEs })
            {
                throw new NotSupportedException($"Mixed DXBC and native GLSL stages are not supported on OpenGL (stage {stage}).");
            }
            string source = Encoding.UTF8.GetString(native.Bytecode);
            if (string.IsNullOrWhiteSpace(source))
            {
                throw new System.IO.InvalidDataException($"Native GLSL source for stage {stage} is empty.");
            }
            return new TranslatedGlslStage(stage, source);
        }

        var vs = RequireGlslStage(desc.NativeVertex, DxbcShaderStage.Vertex);
        TranslatedGlslStage? ps = desc.NativeFragment != null ? RequireGlslStage(desc.NativeFragment, DxbcShaderStage.Pixel) : null;
        TranslatedGlslStage? gs = desc.NativeGeometry != null ? RequireGlslStage(desc.NativeGeometry, DxbcShaderStage.Geometry) : null;
        TranslatedGlslStage? hs = desc.NativeHull != null ? RequireGlslStage(desc.NativeHull, DxbcShaderStage.Hull) : null;
        TranslatedGlslStage? ds = desc.NativeDomain != null ? RequireGlslStage(desc.NativeDomain, DxbcShaderStage.Domain) : null;

        var resolvedAttrs = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
        var vInputs = new GlslVertexInputBinding[resolvedAttrs.Length];
        for (int i = 0; i < resolvedAttrs.Length; i++)
        {
            var a = resolvedAttrs[i];
            var compType = a.Format == PreviewVertexAttributeFormat.UInt32 ? DxbcComponentType.UInt32 : DxbcComponentType.Float32;
            vInputs[i] = new GlslVertexInputBinding(i, a.SemanticName, (uint)a.SemanticIndex, (uint)i, a.ComponentCount, compType);
        }

        var uniformBuffers = new List<GlslUniformBufferBinding>();
        var combinedSamplers = new List<GlslCombinedSamplerBinding>();
        var storageBuffers = new List<GlslStorageBufferBinding>();
        var fragmentOutputs = new List<GlslFragmentOutputBinding>();
        var usedUniformBindings = new HashSet<int>();
        var usedTextureUnits = new HashSet<int>();
        var usedStorageBindings = new HashSet<int>();
        var usedImageUnits = new HashSet<int>();
        var uniformBindingByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var samplerUnitByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var storageBindingByName = new Dictionary<string, int>(StringComparer.Ordinal);
        int nextUniformBinding = 0;
        int nextTextureUnit = 0;
        int nextStorageBinding = 0;
        int nextImageUnit = 0;

        var stages = new (TranslatedGlslStage? Stage, string Stripped)[]
        {
            (vs, StripGlslComments(vs.GlslSource)),
            (hs, hs != null ? StripGlslComments(hs.GlslSource) : string.Empty),
            (ds, ds != null ? StripGlslComments(ds.GlslSource) : string.Empty),
            (gs, gs != null ? StripGlslComments(gs.GlslSource) : string.Empty),
            (ps, ps != null ? StripGlslComments(ps.GlslSource) : string.Empty)
        };

        for (int s = 0; s < stages.Length; s++)
        {
            if (stages[s].Stage == null) continue;
            string stripped = stages[s].Stripped;
            CollectExplicitGlslBindings(stripped, usedUniformBindings, usedTextureUnits, usedStorageBindings, usedImageUnits);
        }

        for (int s = 0; s < stages.Length; s++)
        {
            if (stages[s].Stage is not { } stage) continue;
            ReflectNativeGlslStageResources(
                stage.Stage,
                stages[s].Stripped,
                uniformBuffers,
                combinedSamplers,
                storageBuffers,
                images: null,
                usedUniformBindings,
                usedTextureUnits,
                usedStorageBindings,
                usedImageUnits,
                uniformBindingByName,
                samplerUnitByName,
                storageBindingByName,
                ref nextUniformBinding,
                ref nextTextureUnit,
                ref nextStorageBinding,
                ref nextImageUnit, out _);
        }

        bool writesDepth = false;
        if (ps != null)
        {
            string psStripped = stages[4].Stripped;
            writesDepth = GlslFragDepthRegex.IsMatch(psStripped);
            var usedOutputLocations = new HashSet<int>();
            foreach (Match outMatch in GlslFragmentOutputRegex.Matches(psStripped))
            {
                string outName = outMatch.Groups["name"].Value;
                if (outName.StartsWith("gl_", StringComparison.Ordinal)) continue;
                string layout = ExtractGlslLayoutClauses(outMatch.Groups["prefix"].Value, outMatch.Groups["mid"].Value);
                if (TryParseGlslLocation(layout, out int explicitLoc))
                {
                    int arrayLen = ParseOptionalArrayCount(outMatch.Groups["count"].Value);
                    for (int idx = 0; idx < arrayLen; idx++)
                    {
                        usedOutputLocations.Add(explicitLoc + idx);
                    }
                }
            }
            int nextOutputLocation = 0;
            var seenOutputs = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match outMatch in GlslFragmentOutputRegex.Matches(psStripped))
            {
                string outName = outMatch.Groups["name"].Value;
                if (outName.StartsWith("gl_", StringComparison.Ordinal) || !seenOutputs.Add(outName)) continue;
                string layout = ExtractGlslLayoutClauses(outMatch.Groups["prefix"].Value, outMatch.Groups["mid"].Value);
                int arrayLen = ParseOptionalArrayCount(outMatch.Groups["count"].Value);
                if (TryParseGlslLocation(layout, out int explicitLoc))
                {
                    for (int idx = 0; idx < arrayLen; idx++)
                    {
                        fragmentOutputs.Add(new GlslFragmentOutputBinding(explicitLoc + idx, arrayLen > 1 ? $"{outName}[{idx}]" : outName));
                    }
                }
                else
                {
                    for (int idx = 0; idx < arrayLen; idx++)
                    {
                        while (usedOutputLocations.Contains(nextOutputLocation)) nextOutputLocation++;
                        usedOutputLocations.Add(nextOutputLocation);
                        fragmentOutputs.Add(new GlslFragmentOutputBinding(nextOutputLocation, arrayLen > 1 ? $"{outName}[{idx}]" : outName));
                        nextOutputLocation++;
                    }
                }
            }
        }

        int tessControlPoints = 0;
        if (hs != null)
        {
            var verticesMatch = GlslTessVerticesRegex.Match(stages[1].Stripped);
            if (verticesMatch.Success && int.TryParse(verticesMatch.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cp) && cp > 0)
            {
                tessControlPoints = cp;
            }
        }

        return new TranslatedGraphicsProgram(
            _profile,
            vs,
            ps,
            gs,
            hs,
            ds,
            UsesSynthesizedLayerGeometryShader: false,
            vInputs,
            uniformBuffers,
            combinedSamplers,
            storageBuffers,
            fragmentOutputs,
            WritesDepth: writesDepth,
            TessellationControlPoints: tessControlPoints);
    }

    internal BindlessUniform[]? ConfigureProgramBindings(
        uint program,
        IReadOnlyList<GlslUniformBufferBinding> uniformBuffers,
        IReadOnlyList<GlslCombinedSamplerBinding> combinedSamplers,
        IReadOnlyList<GlslStorageBufferBinding> storageBuffers, bool generated = false,
        IReadOnlyList<GlslImageBinding>? images = null)
    {
        if (generated)
        {
            foreach (var storage in storageBuffers)
                _gl.MapStorageBlock(program, storage.GlslName, storage.BindingPoint);
        }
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
            if (images != null)
            {
                // GLSL uniforms default to unit zero when a binding is omitted. Apply
                // our reflection plan after linking or loading a program binary.
                foreach (var image in images)
                {
                    int loc = _gl.GetUniformLocationUtf8(program, image.GlslName);
                    if (loc >= 0) _gl.Uniform1i(loc, image.ImageUnit);
                }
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
        if (generated || images is { Count: > 0 }) _gl.CheckError("Assign OpenGL program bindings");
        return bindless?.ToArray();
    }

    private static VertexAttributeSlot[] BuildSpirvAttributeBindings(PreviewVertexAttribute[] attributes)
    {
        var result = new VertexAttributeSlot[attributes.Length];
        for (int i = 0; i < attributes.Length; i++)
        {
            var a = attributes[i];
            int location = a.Location ?? throw new System.IO.InvalidDataException("Missing SPIR-V input location.");
            var component = a.Format != PreviewVertexAttributeFormat.UInt32 ? DxbcComponentType.Float32
                : a.Signed ? DxbcComponentType.SInt32 : DxbcComponentType.UInt32;
            result[i] = new VertexAttributeSlot(location, a.ComponentCount, a.ByteOffset, a.InputSlot, a.Format, component);
        }
        return result;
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
        if (pipeline.LastVariant is { } last && (pipeline.Generated != null || Matches(last, outputs)))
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
            TranslatorVersion: pipeline.Generated != null ? OpenGlSpirvSource.Version :
                pipeline.IsNativeGlsl ? "native-glsl-v1" : DxbcToGlslTranslator.DxbcToGlslTranslatorVersion);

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

        TranslatedComputeProgram translated;
        HashSet<int>? readOnlyImages = null;
        if (pipeline.IsNativeGlsl)
        {
            string glslSource = Encoding.UTF8.GetString(pipeline.Desc.NativeCompute!.Bytecode);
            if (string.IsNullOrWhiteSpace(glslSource))
            {
                throw new System.IO.InvalidDataException("Native GLSL compute shader source is empty.");
            }
            translated = ReflectNativeGlslCompute(glslSource, _profile, out readOnlyImages);
            if (pipeline.Generated != null)
                translated = pipeline.Generated.Apply(translated);
        }
        else
        {
            translated = DxbcToGlslTranslator.TranslateCompute(
                new DxbcComputeTranslationRequest(pipeline.Desc.Kernel.Stage.Bytecode, _profile, uavFormats),
                shareHub,
                out bool glslHit,
                out bool glslDiskHit,
                out _);
            if (glslHit) _glslCacheHits++;
            else if (glslDiskHit) _glslDiskHits++;
            else _glslTranslations++;
        }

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
            ConfigureProgramBindings(program, translated.UniformBuffers, translated.CombinedSamplers,
                translated.StorageBuffers, pipeline.Generated != null, pipeline.IsNativeGlsl ? translated.Images : null);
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
                SharedProgram: program) { ReadOnlyImages = readOnlyImages };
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

    private static readonly Regex GlslLocalSizeRegex = new(
        @"layout\s*\((?<layout>[^)]*)\)\s*in\s*;",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslLocalSizeAxisRegex = new(
        @"\blocal_size_(?<axis>[xyz])\s*=\s*(?<value>\d+)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslBindingRegex = new(
        @"\bbinding\s*=\s*(?<value>\d+)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslLocationRegex = new(
        @"\blocation\s*=\s*(?<value>\d+)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslLayoutClauseRegex = new(
        @"layout\s*\((?<layout>[^)]*)\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslTessVerticesRegex = new(
        @"layout\s*\([^)]*\bvertices\s*=\s*(?<value>\d+)\b[^)]*\)\s*out\s*;",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslFragDepthRegex = new(
        @"\bgl_FragDepth\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslUniformBlockRegex = new(
        @"(?<prefix>(?:layout\s*\([^)]*\)\s*|\b(?:std140|std430|shared|packed|row_major|column_major|highp|mediump|lowp)\b\s+)*)\buniform\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\{",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslStorageBufferRegex = new(
        @"(?<prefix>(?:layout\s*\([^)]*\)\s*|\b(?:readonly|writeonly|coherent|volatile|restrict|std140|std430|shared|packed|row_major|column_major)\b\s+)*)\bbuffer\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\{",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslResourceUniformRegex = new(
        @"(?<prefix>(?:layout\s*\([^)]*\)\s*|\b(?:readonly|writeonly|coherent|volatile|restrict|highp|mediump|lowp)\b\s+)*)\buniform\s+(?<mid>(?:layout\s*\([^)]*\)\s*|\b(?:readonly|writeonly|coherent|volatile|restrict|highp|mediump|lowp)\b\s+)*)(?<type>[iu]?(?:image|sampler)(?:2DMSArray|2DMS|CubeArray|Cube|2DArray|2D|1DArray|1D|3D|Buffer)(?:Shadow)?)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:\[[^\]]*\])?\s*;",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GlslFragmentOutputRegex = new(
        @"(?<prefix>(?:layout\s*\([^)]*\)\s*|\b(?:flat|smooth|noperspective|centroid|sample|highp|mediump|lowp)\b\s+)*)\bout\s+(?<mid>(?:layout\s*\([^)]*\)\s*|\b(?:flat|smooth|noperspective|centroid|sample|highp|mediump|lowp)\b\s+)*)(?:[iu]?vec[234]|float|int|uint)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:\[(?<count>\d+)\])?\s*;",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static TranslatedComputeProgram ReflectNativeGlslCompute(string glslSource, GlslTargetProfile profile,
        out HashSet<int>? readOnlyImages)
    {
        string stripped = StripGlslComments(glslSource);

        uint threadsX = 1u;
        uint threadsY = 1u;
        uint threadsZ = 1u;
        foreach (Match localMatch in GlslLocalSizeRegex.Matches(stripped))
        {
            string layout = localMatch.Groups["layout"].Value;
            foreach (Match axisMatch in GlslLocalSizeAxisRegex.Matches(layout))
            {
                if (!uint.TryParse(axisMatch.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint value) || value == 0u)
                {
                    continue;
                }
                switch (axisMatch.Groups["axis"].Value)
                {
                    case "x": threadsX = value; break;
                    case "y": threadsY = value; break;
                    case "z": threadsZ = value; break;
                }
            }
        }

        var uniformBuffers = new List<GlslUniformBufferBinding>();
        var storageBuffers = new List<GlslStorageBufferBinding>();
        var combinedSamplers = new List<GlslCombinedSamplerBinding>();
        var images = new List<GlslImageBinding>();
        var usedUniformBindings = new HashSet<int>();
        var usedTextureUnits = new HashSet<int>();
        var usedStorageBindings = new HashSet<int>();
        var usedImageUnits = new HashSet<int>();
        var uniformBindingByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var samplerUnitByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var storageBindingByName = new Dictionary<string, int>(StringComparer.Ordinal);
        int nextUniformBinding = 0;
        int nextTextureUnit = 0;
        int nextStorageBinding = 0;
        int nextImageUnit = 0;

        CollectExplicitGlslBindings(stripped, usedUniformBindings, usedTextureUnits, usedStorageBindings, usedImageUnits);
        ReflectNativeGlslStageResources(
            DxbcShaderStage.Compute,
            stripped,
            uniformBuffers,
            combinedSamplers,
            storageBuffers,
            images,
            usedUniformBindings,
            usedTextureUnits,
            usedStorageBindings,
            usedImageUnits,
            uniformBindingByName,
            samplerUnitByName,
            storageBindingByName,
            ref nextUniformBinding,
            ref nextTextureUnit,
            ref nextStorageBinding,
            ref nextImageUnit, out readOnlyImages);

        return new TranslatedComputeProgram(
            profile,
            new TranslatedGlslStage(DxbcShaderStage.Compute, glslSource),
            ThreadsX: threadsX,
            ThreadsY: threadsY,
            ThreadsZ: threadsZ,
            UniformBuffers: uniformBuffers,
            CombinedSamplers: combinedSamplers,
            StorageBuffers: storageBuffers,
            Images: images);
    }

    private static void CollectExplicitGlslBindings(
        string stripped,
        HashSet<int> usedUniformBindings,
        HashSet<int> usedTextureUnits,
        HashSet<int> usedStorageBindings,
        HashSet<int> usedImageUnits)
    {
        foreach (Match ubMatch in GlslUniformBlockRegex.Matches(stripped))
        {
            string layout = ExtractGlslLayoutClauses(ubMatch.Groups["prefix"].Value, string.Empty);
            if (TryParseGlslBinding(layout, out int binding)) usedUniformBindings.Add(binding);
        }
        foreach (Match sbMatch in GlslStorageBufferRegex.Matches(stripped))
        {
            string layout = ExtractGlslLayoutClauses(sbMatch.Groups["prefix"].Value, string.Empty);
            if (TryParseGlslBinding(layout, out int binding)) usedStorageBindings.Add(binding);
        }
        foreach (Match resMatch in GlslResourceUniformRegex.Matches(stripped))
        {
            string layout = ExtractGlslLayoutClauses(resMatch.Groups["prefix"].Value, resMatch.Groups["mid"].Value);
            if (!TryParseGlslBinding(layout, out int binding)) continue;
            if (resMatch.Groups["type"].Value.Contains("image", StringComparison.Ordinal))
            {
                usedImageUnits.Add(binding);
            }
            else
            {
                usedTextureUnits.Add(binding);
            }
        }
    }

    private static void ReflectNativeGlslStageResources(
        DxbcShaderStage stage,
        string stripped,
        List<GlslUniformBufferBinding> uniformBuffers,
        List<GlslCombinedSamplerBinding> combinedSamplers,
        List<GlslStorageBufferBinding> storageBuffers,
        List<GlslImageBinding>? images,
        HashSet<int> usedUniformBindings,
        HashSet<int> usedTextureUnits,
        HashSet<int> usedStorageBindings,
        HashSet<int> usedImageUnits,
        Dictionary<string, int> uniformBindingByName,
        Dictionary<string, int> samplerUnitByName,
        Dictionary<string, int> storageBindingByName,
        ref int nextUniformBinding,
        ref int nextTextureUnit,
        ref int nextStorageBinding,
        ref int nextImageUnit, out HashSet<int>? readOnlyImages)
    {
        readOnlyImages = null;
        var seenUniformBlocks = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match ubMatch in GlslUniformBlockRegex.Matches(stripped))
        {
            string blockName = ubMatch.Groups["name"].Value;
            if (!seenUniformBlocks.Add(blockName))
            {
                continue;
            }
            string layout = ExtractGlslLayoutClauses(ubMatch.Groups["prefix"].Value, string.Empty);
            int binding;
            if (TryParseGlslBinding(layout, out int explicitBinding))
            {
                binding = explicitBinding;
                usedUniformBindings.Add(binding);
            }
            else if (uniformBindingByName.TryGetValue(blockName, out int existingBinding))
            {
                binding = existingBinding;
            }
            else
            {
                while (usedUniformBindings.Contains(nextUniformBinding)) nextUniformBinding++;
                binding = nextUniformBinding++;
                usedUniformBindings.Add(binding);
            }
            uniformBindingByName[blockName] = binding;
            uniformBuffers.Add(new GlslUniformBufferBinding(
                stage,
                binding,
                blockName,
                binding,
                Vec4Count: 0));
        }

        var seenStorageBlocks = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match sbMatch in GlslStorageBufferRegex.Matches(stripped))
        {
            string blockName = sbMatch.Groups["name"].Value;
            if (!seenStorageBlocks.Add(blockName))
            {
                continue;
            }
            string prefix = sbMatch.Groups["prefix"].Value;
            string layout = ExtractGlslLayoutClauses(prefix, string.Empty);
            bool isReadOnly = HasGlslQualifierToken(prefix, "readonly");
            int binding;
            if (TryParseGlslBinding(layout, out int explicitBinding))
            {
                binding = explicitBinding;
                usedStorageBindings.Add(binding);
            }
            else if (storageBindingByName.TryGetValue(blockName, out int existingBinding))
            {
                binding = existingBinding;
            }
            else
            {
                while (usedStorageBindings.Contains(nextStorageBinding)) nextStorageBinding++;
                binding = nextStorageBinding++;
                usedStorageBindings.Add(binding);
            }
            storageBindingByName[blockName] = binding;
            storageBuffers.Add(new GlslStorageBufferBinding(
                stage,
                binding,
                IsUnorderedAccess: !isReadOnly,
                IsAppendBuffer: false,
                UsesTextureBuffer: false,
                BindingPoint: binding,
                TextureUnit: -1,
                CounterBindingPoint: -1,
                GlslName: blockName,
                ElementStride: 0u));
        }

        var seenUniforms = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match resMatch in GlslResourceUniformRegex.Matches(stripped))
        {
            string name = resMatch.Groups["name"].Value;
            if (!seenUniforms.Add(name))
            {
                continue;
            }
            string prefix = resMatch.Groups["prefix"].Value;
            string mid = resMatch.Groups["mid"].Value;
            string layout = ExtractGlslLayoutClauses(prefix, mid);
            string type = resMatch.Groups["type"].Value;
            string quals = $"{prefix} {mid}";

            DxbcReturnType returnType = type.StartsWith("image", StringComparison.Ordinal) ? DxbcReturnType.Float : type[0] switch
            {
                'i' => DxbcReturnType.SInt,
                'u' => DxbcReturnType.UInt,
                _ => DxbcReturnType.Float
            };

            if (type.Contains("image", StringComparison.Ordinal))
            {
                if (images == null) continue;
                int imageUnit;
                if (TryParseGlslBinding(layout, out int explicitBinding))
                {
                    imageUnit = explicitBinding;
                    usedImageUnits.Add(imageUnit);
                }
                else
                {
                    while (usedImageUnits.Contains(nextImageUnit)) nextImageUnit++;
                    imageUnit = nextImageUnit++;
                    usedImageUnits.Add(imageUnit);
                }
                var dim = MapGlslResourceDimension(type);
                var fmt = ParseGlslImageFormat(layout, returnType, out string explicitFormat);
                bool isReadOnly = HasGlslQualifierToken(quals, "readonly");
                bool isWriteOnly = HasGlslQualifierToken(quals, "writeonly");
                // Access is a property of the unit bound by glBindImageTexture. All
                // uniforms on that unit must see the union of the declared permissions.
                for (int i = 0; i < images.Count; i++)
                {
                    var other = images[i];
                    if (other.ImageUnit != imageUnit) continue;
                    if (other.Dimension != dim || other.ReturnType != returnType || other.Format != fmt ||
                        other.ExplicitGlslFormat != explicitFormat)
                        throw new NotSupportedException($"OpenGL image unit {imageUnit} has incompatible declarations for '{other.GlslName}' and '{name}'.");
                    bool wasReadOnly = readOnlyImages?.Contains(imageUnit) == true;
                    if (other.IsReadWrite || wasReadOnly != isReadOnly || !isReadOnly && !isWriteOnly)
                    {
                        isReadOnly = isWriteOnly = false;
                        if (!other.IsReadWrite) images[i] = other with { IsReadWrite = true };
                    }
                }
                if (isReadOnly) (readOnlyImages ??= []).Add(imageUnit);
                else readOnlyImages?.Remove(imageUnit);
                images.Add(new GlslImageBinding(
                    DxbcUavSlot: imageUnit,
                    ImageUnit: imageUnit,
                    GlslName: name,
                    Dimension: dim,
                    ReturnType: returnType,
                    Format: fmt,
                    IsReadWrite: !isReadOnly && !isWriteOnly)
                {
                    ExplicitGlslFormat = explicitFormat
                });
            }
            else
            {
                int textureUnit;
                if (TryParseGlslBinding(layout, out int explicitBinding))
                {
                    textureUnit = explicitBinding;
                    usedTextureUnits.Add(textureUnit);
                }
                else if (samplerUnitByName.TryGetValue(name, out int existingUnit))
                {
                    textureUnit = existingUnit;
                }
                else
                {
                    while (usedTextureUnits.Contains(nextTextureUnit)) nextTextureUnit++;
                    textureUnit = nextTextureUnit++;
                    usedTextureUnits.Add(textureUnit);
                }
                samplerUnitByName[name] = textureUnit;
                combinedSamplers.Add(new GlslCombinedSamplerBinding(
                    stage,
                    TextureSlot: textureUnit,
                    SamplerSlot: textureUnit,
                    GlslUniformName: name,
                    TextureUnit: textureUnit,
                    Dimension: MapGlslResourceDimension(type),
                    IsShadowComparison: type.Contains("Shadow", StringComparison.Ordinal),
                    IsMultisampled: type.Contains("2DMS", StringComparison.Ordinal),
                    ReturnType: returnType));
            }
        }
    }

    private static string ExtractGlslLayoutClauses(string prefix, string mid)
    {
        StringBuilder? sb = null;
        foreach (Match m in GlslLayoutClauseRegex.Matches(prefix))
        {
            sb ??= new StringBuilder();
            if (sb.Length > 0) sb.Append(',');
            sb.Append(m.Groups["layout"].Value);
        }
        if (!string.IsNullOrEmpty(mid))
        {
            foreach (Match m in GlslLayoutClauseRegex.Matches(mid))
            {
                sb ??= new StringBuilder();
                if (sb.Length > 0) sb.Append(',');
                sb.Append(m.Groups["layout"].Value);
            }
        }
        return sb?.ToString() ?? string.Empty;
    }

    private static bool HasGlslQualifierToken(string text, string qualifier)
    {
        int start = 0;
        while (start < text.Length)
        {
            int idx = text.IndexOf(qualifier, start, StringComparison.Ordinal);
            if (idx < 0) return false;
            bool leftOk = idx == 0 || (!char.IsLetterOrDigit(text[idx - 1]) && text[idx - 1] != '_');
            int end = idx + qualifier.Length;
            bool rightOk = end == text.Length || (!char.IsLetterOrDigit(text[end]) && text[end] != '_');
            if (leftOk && rightOk) return true;
            start = end;
        }
        return false;
    }

    private static bool TryParseGlslLocation(string layout, out int location)
    {
        if (!string.IsNullOrEmpty(layout))
        {
            var match = GlslLocationRegex.Match(layout);
            if (match.Success && int.TryParse(match.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out location))
            {
                return true;
            }
        }
        location = -1;
        return false;
    }

    private static int ParseOptionalArrayCount(string countText) =>
        !string.IsNullOrEmpty(countText)
        && int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
        && parsed > 0
            ? parsed
            : 1;

    private static bool TryParseGlslBinding(string layout, out int binding)
    {
        if (!string.IsNullOrEmpty(layout))
        {
            var match = GlslBindingRegex.Match(layout);
            if (match.Success && int.TryParse(match.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out binding))
            {
                return true;
            }
        }
        binding = -1;
        return false;
    }

    private static DxbcResourceDimension MapGlslResourceDimension(string glslType)
    {
        if (glslType.Contains("CubeArray", StringComparison.Ordinal)) return DxbcResourceDimension.TextureCubeArray;
        if (glslType.Contains("Cube", StringComparison.Ordinal)) return DxbcResourceDimension.TextureCube;
        if (glslType.Contains("2DMSArray", StringComparison.Ordinal)) return DxbcResourceDimension.Texture2DMultisampleArray;
        if (glslType.Contains("2DMS", StringComparison.Ordinal)) return DxbcResourceDimension.Texture2DMultisample;
        if (glslType.Contains("2DArray", StringComparison.Ordinal)) return DxbcResourceDimension.Texture2DArray;
        if (glslType.Contains("1DArray", StringComparison.Ordinal)) return DxbcResourceDimension.Texture1DArray;
        if (glslType.Contains("3D", StringComparison.Ordinal)) return DxbcResourceDimension.Texture3D;
        if (glslType.Contains("Buffer", StringComparison.Ordinal)) return DxbcResourceDimension.Buffer;
        if (glslType.Contains("1D", StringComparison.Ordinal)) return DxbcResourceDimension.Texture1D;
        return DxbcResourceDimension.Texture2D;
    }

    private static readonly char[] GlslLayoutSeparators = [',', ' ', '\t', '\r', '\n'];

    private static DxbcImageFormat ParseGlslImageFormat(string layout, DxbcReturnType returnType, out string explicitFormat)
    {
        if (!string.IsNullOrEmpty(layout))
        {
            string[] tokens = layout.Split(GlslLayoutSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i];
                if (token.Contains('=')) continue;
                switch (token)
                {
                    case "rgba32f": explicitFormat = token; return DxbcImageFormat.Rgba32Float;
                    case "rgba16f": explicitFormat = token; return DxbcImageFormat.Rgba16Float;
                    case "rg32f": explicitFormat = token; return DxbcImageFormat.Rgba32Float;
                    case "rg16f": explicitFormat = token; return DxbcImageFormat.Rg16Float;
                    case "r11f_g11f_b10f": explicitFormat = token; return DxbcImageFormat.Rgba16Float;
                    case "r32f": explicitFormat = token; return DxbcImageFormat.R32Float;
                    case "r16f": explicitFormat = token; return DxbcImageFormat.R16Float;
                    case "rgba16":
                    case "rgba16_snorm":
                    case "rgb10_a2":
                        explicitFormat = token;
                        return DxbcImageFormat.Rgba16Float;
                    case "rgba8":
                    case "rgba8_snorm":
                        explicitFormat = token;
                        return DxbcImageFormat.Rgba8Unorm;
                    case "rg16":
                    case "rg16_snorm":
                        explicitFormat = token;
                        return DxbcImageFormat.Rg16Float;
                    case "rg8":
                    case "rg8_snorm":
                        explicitFormat = token;
                        return DxbcImageFormat.Rg8Unorm;
                    case "r16":
                    case "r16_snorm":
                        explicitFormat = token;
                        return DxbcImageFormat.R16Unorm;
                    case "r8":
                    case "r8_snorm":
                        explicitFormat = token;
                        return DxbcImageFormat.R8Unorm;
                    case "rgba32ui":
                    case "rgba32i":
                    case "rg32ui":
                    case "rg32i":
                        explicitFormat = token;
                        return DxbcImageFormat.Rgba32Float;
                    case "rgba16ui":
                    case "rgba16i":
                    case "rgb10_a2ui":
                        explicitFormat = token;
                        return DxbcImageFormat.Rgba16Float;
                    case "rgba8ui":
                    case "rgba8i":
                        explicitFormat = token;
                        return DxbcImageFormat.Rgba8Unorm;
                    case "rg16ui":
                    case "rg16i":
                        explicitFormat = token;
                        return DxbcImageFormat.Rg16Float;
                    case "rg8ui":
                    case "rg8i":
                        explicitFormat = token;
                        return DxbcImageFormat.Rg8Unorm;
                    case "r32ui":
                    case "r32i":
                        explicitFormat = token;
                        return DxbcImageFormat.R32Float;
                    case "r16ui":
                    case "r16i":
                        explicitFormat = token;
                        return DxbcImageFormat.R16Float;
                    case "r8ui":
                    case "r8i":
                        explicitFormat = token;
                        return DxbcImageFormat.R8Unorm;
                }
            }
        }
        if (returnType == DxbcReturnType.SInt)
        {
            explicitFormat = "rgba32i";
            return DxbcImageFormat.Rgba32Float;
        }
        if (returnType == DxbcReturnType.UInt)
        {
            explicitFormat = "rgba32ui";
            return DxbcImageFormat.Rgba32Float;
        }
        explicitFormat = "rgba16f";
        return DxbcImageFormat.Rgba16Float;
    }

    private static string StripGlslComments(string source)
    {
        var sb = new StringBuilder(source.Length);
        int i = 0;
        while (i < source.Length)
        {
            if (i + 1 < source.Length && source[i] == '/' && source[i + 1] == '/')
            {
                i += 2;
                while (i < source.Length && source[i] != '\n') i++;
                continue;
            }
            if (i + 1 < source.Length && source[i] == '/' && source[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                i = i + 1 < source.Length ? i + 2 : source.Length;
                continue;
            }
            sb.Append(source[i++]);
        }
        return sb.ToString();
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
