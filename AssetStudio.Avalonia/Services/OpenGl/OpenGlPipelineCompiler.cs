using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe class OpenGlPipelineCompiler(
    GlDispatchTable _gl, OpenGlContextCapabilities _caps, GlslTargetProfile _profile,
    OpenGlResourceTable resources, bool supportsAppend)
{
    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (desc.IsBokehCollect && !supportsAppend)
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

            long fallbackSourceBytes =
                Encoding.UTF8.GetByteCount(translated.Vertex.GlslSource) +
                (translated.TessControl != null ? Encoding.UTF8.GetByteCount(translated.TessControl.GlslSource) : 0L) +
                (translated.TessEvaluation != null ? Encoding.UTF8.GetByteCount(translated.TessEvaluation.GlslSource) : 0L) +
                (translated.Geometry != null ? Encoding.UTF8.GetByteCount(translated.Geometry.GlslSource) : 0L) +
                (translated.Fragment != null ? Encoding.UTF8.GetByteCount(translated.Fragment.GlslSource) : 0L);
            long programBytes = _gl.MeasureProgramBytes(program, fallbackSourceBytes);

            int id = resources.NextId();
            resources.Add(id, new GlGraphicsPipelineResource(program, vao, desc, translated, attributeBindings, bindless, programBytes));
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
        int id = resources.NextId();
        resources.Add(id, new GlComputePipelineResource(desc, parsed));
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
        GlComputePipelineResource pipeline, Dictionary<int, GpuTextureHandle> outputs)
    {
        // A dispatch usually keeps its UAV layout. No formatted string, sorting,
        // dictionary allocation or compilation is needed on a cache hit.
        if (pipeline.LastVariant is { } last && Matches(last, outputs)) return last;
        foreach (var cached in pipeline.CompiledVariants)
        {
            if (ReferenceEquals(cached, pipeline.LastVariant) || !Matches(cached, outputs)) continue;
            pipeline.LastVariant = cached;
            return cached;
        }

        var uavFormats = new Dictionary<int, DxbcImageFormat>(outputs.Count);
        foreach (var (slot, handle) in outputs)
            uavFormats.Add(slot, OpenGlConversions.MapToDxbcImageFormat(resources.GetTexture(handle).Desc.Format));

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

        try
        {
            long fallbackSourceBytes = Encoding.UTF8.GetByteCount(translated.Compute.GlslSource);
            long programBytes = _gl.MeasureProgramBytes(program, fallbackSourceBytes);
            var compiled = new GlCompiledComputeVariant(program, translated, uavFormats, programBytes);
            pipeline.CompiledVariants.Add(compiled);
            pipeline.LastVariant = compiled;
            return compiled;
        }
        catch
        {
            _gl.DeleteProgram(program);
            throw;
        }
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
