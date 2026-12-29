using System;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal static class OpenGlSpirvSource
{
    internal const string Version = "assetstudio-glsl450-v2";
    internal static bool Requested => Environment.GetEnvironmentVariable("ASSETSTUDIO_OPENGL_SPIRV_SOURCE") == "1";

    private readonly record struct SourceKey(ShaderContentDigest Digest, string Entry, ShaderPreviewProgramKind Kind, string Version);

    internal static PreviewNativeShaderStage Emit(ShaderPreviewStage stage, ShaderPreviewProgramKind kind, IShaderArtifactShareHub hub)
    {
        if (!PreviewSpirv.IsModule(stage.Bytecode))
            throw new NotSupportedException($"The OpenGL source diagnostic requires native SPIR-V for {kind}.");
        var key = new SourceKey(ShaderContentDigest.Compute(stage.Bytecode), stage.EntryPoint, kind, Version);
        var cache = hub.GetOrCreateCache<SourceKey, PreviewNativeShaderStage>("preview.opengl.generated");
        return cache.GetOrAdd(key, k =>
        {
            var query = PreviewSpirv.Resolve(stage.Bytecode, k.Entry, k.Kind, k.Digest, hub);
            foreach (var r in query.Interface.Resources)
            {
                if (r.Usage == ShaderUsage.Declared)
                    continue;
                var type = query.Program.Definition(r.TypeId);
                if (kind != ShaderPreviewProgramKind.Pixel || r.Kind != ResourceKind.Combined || type.Op != 27 || r.Count != 1)
                    throw new NotSupportedException("The OpenGL source diagnostic supports only individual combined fragment textures.");
                var texture = query.Program.Definition(type[1]);
                if (texture.Op != 25 || texture[2] != 1 || texture[3] == 1 || texture[4] != 0 || texture[5] != 0)
                    throw new NotSupportedException("The OpenGL source diagnostic requires single-sample 2D color textures.");
            }
            var queryKey = new PreviewSpirv.QueryKey(k.Digest, k.Entry, query.Entry.Stage.ToUnity(), ShaderContentDigest.Zero);
            GeneratedShader source;
            try
            {
                source = ShaderInspectionService.GetGenerated(hub, queryKey, query, ShaderTarget.Glsl);
            }
            catch (ShaderFault failure)
            {
                throw new NotSupportedException($"SPIR-V GLSL emission for {kind} '{k.Entry}' failed. {failure.Message}", failure);
            }
            foreach (var binding in source.Bindings)
                if (binding.Register != "texture" || binding.Set != 0 || binding.Slot != binding.Binding)
                    throw new NotSupportedException($"GLSL resource %{binding.Id} requires a different OpenGL descriptor mapping.");
            return new PreviewNativeShaderStage(PreviewShaderIrFormat.GlslCore, Encoding.UTF8.GetBytes(source.Text), source.EntryPoint);
        }, value => value.Bytecode.LongLength + value.EntryPoint.Length * sizeof(char));
    }

    internal static PreviewGraphicsPipelineDesc Prepare(
        PreviewGraphicsPipelineDesc desc, IShaderArtifactShareHub hub, PreviewDeviceCapabilities caps, bool supportsGl45)
    {
        if (!supportsGl45 || !caps.SupportsClipControlZeroToOne)
            throw new NotSupportedException("The SPIR-V source diagnostic requires OpenGL 4.5 and zero-to-one clip control.");
        if (desc.Geometry != null || desc.Hull != null || desc.Domain != null || desc.NativeGeometry != null ||
            desc.NativeHull != null || desc.NativeDomain != null || desc.NativeFragment != null || desc.NativeVertex != null ||
            desc.SpecializationConstants is { Count: > 0 } || desc.Vertex.SpecializationConstants.Length != 0 ||
            desc.Fragment is not { } fragment || fragment.SpecializationConstants.Length != 0 || desc.OutputArraySize != 1)
            throw new NotSupportedException("The OpenGL source diagnostic requires an unspecialized SPIR-V vertex and fragment pair.");

        var vs = PreviewSpirv.Resolve(desc.Vertex.Bytecode, desc.Vertex.EntryPoint, ShaderPreviewProgramKind.Vertex,
            ShaderContentDigest.Compute(desc.Vertex.Bytecode), hub).Interface;
        var ps = PreviewSpirv.Resolve(fragment.Bytecode, fragment.EntryPoint, ShaderPreviewProgramKind.Pixel,
            ShaderContentDigest.Compute(fragment.Bytecode), hub).Interface;
        PreviewSpirv.Link(vs, ps);
        foreach (var resource in ps.Resources)
        {
            if (resource.Usage == ShaderUsage.Declared)
                continue;
            if (!fragment.Textures.Any(t => t.DescriptorSet == resource.Set && t.Slot == resource.Binding &&
                    t.SamplerSlot == t.Slot && t.Dimension == ShaderPreviewTextureDimension.Texture2D && !t.IsMultiSampled))
                throw new InvalidDataException($"No matching OpenGL texture/sampler at binding {resource.Binding}.");
        }
        var colors = PreviewSpirv.Attachments(ps);
        colors.Validate(Math.Min(caps.MaxColorAttachments, desc.EffectiveColorTargetCount));
        foreach (var input in vs.Inputs)
        {
            if (input.BuiltIn.HasValue || input.Usage == ShaderUsage.Declared)
                continue;
            if (input.Location is not { } loc || !desc.VertexAttributes.Any(a => a.Location == loc &&
                    a.ComponentCount >= input.Components + (input.Component ?? 0) && a.ComponentCount <= 4 &&
                    a.ByteOffset >= 0 && (long)a.ByteOffset + a.ComponentCount * sizeof(float) <= desc.VertexStride &&
                    (input.Scalar == "float" ? a.Format == PreviewVertexAttributeFormat.Float :
                        a.Format == PreviewVertexAttributeFormat.UInt32 && a.Signed == (input.Scalar == "int"))))
                throw new InvalidDataException($"The mesh does not supply vertex location {input.Location}.");
        }
        return desc with
        {
            ColorTargetBlends = PreviewSpirv.MaskUnusedColors(desc, colors),
            NativeVertex = Emit(desc.Vertex, ShaderPreviewProgramKind.Vertex, hub),
            NativeFragment = Emit(fragment, ShaderPreviewProgramKind.Pixel, hub)
        };
    }
}
