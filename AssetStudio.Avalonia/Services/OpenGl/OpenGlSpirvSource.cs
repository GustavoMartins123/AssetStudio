using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal static class OpenGlSpirvSource
{
    internal const string Version = "assetstudio-glsl450-v3";
    internal static bool Requested => GraphicsRouting.Current.UsesOpenGlSpirvSource;

    internal static PreviewNativeShaderStage Emit(ShaderPreviewStage stage, ShaderPreviewProgramKind kind,
        IShaderArtifactShareHub hub) =>
        Encode(new ShaderInspectionService(hub).PrepareDeviceShader(stage, kind, ShaderTarget.Glsl), hub);

    internal static PreviewNativeShaderStage Encode(DeviceShaderSource source, IShaderArtifactShareHub hub)
    {
        var cache = hub.GetOrCreateCache<PreviewSpirv.QueryKey, PreviewNativeShaderStage>("preview.opengl.generated." + Version);
        return cache.GetOrAdd(source.Key, _ => new PreviewNativeShaderStage(PreviewShaderIrFormat.GlslCore,
            Encoding.UTF8.GetBytes(source.Generated.Text), source.Generated.EntryPoint),
            stage => stage.Bytecode.LongLength + stage.EntryPoint.Length * sizeof(char));
    }

    internal static PreviewGraphicsPipelineDesc Prepare(PreviewGraphicsPipelineDesc desc,
        IShaderArtifactShareHub hub, PreviewDeviceCapabilities caps, bool supportsGl45, out OpenGlSourceBindings bindings)
    {
        if (!supportsGl45 || !caps.SupportsClipControlZeroToOne)
            throw new NotSupportedException("Generated GLSL requires OpenGL 4.5 and zero-to-one clip control.");
        var program = DeviceShaderProgram.Prepare(desc, hub, ShaderTarget.Glsl, caps);
        bindings = new OpenGlSourceBindings(program.Stages);
        desc = program.Pipeline;
        foreach (var source in program.Stages)
        {
            var stage = Encode(source, hub);
            desc = source.Kind switch
            {
                ShaderPreviewProgramKind.Vertex => desc with { NativeVertex = stage },
                ShaderPreviewProgramKind.Hull => desc with { NativeHull = stage },
                ShaderPreviewProgramKind.Domain => desc with { NativeDomain = stage },
                ShaderPreviewProgramKind.Geometry => desc with { NativeGeometry = stage },
                ShaderPreviewProgramKind.Pixel => desc with { NativeFragment = stage },
                _ => throw new InvalidDataException("Compute in an OpenGL graphics program.")
            };
        }
        return desc;
    }
}

// The generated GLSL has stage-local units. Program linking assigns distinct units,
// while uploads keep the original Unity descriptor or Direct3D register.
internal sealed class OpenGlSourceBindings
{
    private readonly record struct SourceSlot(int Input, int Sampler, int Count, bool Writable);
    private readonly Dictionary<(DxbcShaderStage, string, int), SourceSlot> _slots = new();
    internal ShaderContentDigest Digest { get; }
    internal string SourceDigests { get; }
    internal bool Direct3DClipCoordinates { get; }

    internal OpenGlSourceBindings(IReadOnlyList<DeviceShaderSource> stages)
    {
        Direct3DClipCoordinates = stages.Any(static source =>
            source.Kind == ShaderPreviewProgramKind.Vertex && source.Format is ShaderIrFormat.Dxbc or ShaderIrFormat.Dxil);
        SourceDigests = DeviceShaderProgram.SourceDigests(stages);
        using var key = ShaderDigestBuilder.Create();
        foreach (var source in stages)
        {
            var stage = (DxbcShaderStage)source.Kind;
            key.AppendInt32((int)stage);
            key.AppendInt32((int)source.Format);
            key.AppendDigest(source.Key.Content);
            key.AppendDigest(source.Key.Values);
            key.AppendUtf8(source.Key.Name);
            foreach (var plan in source.Generated.Bindings)
            {
                var resource = source.Resource(plan.Id);
                var image = plan.PairedImageId is { } id ? source.Resource(id) : resource;
                int input = source.InputSlot(image);
                int sampler = resource.Kind is ResourceKind.Sampler or ResourceKind.Combined
                    ? source.SamplerSlot(resource) : -1;
                if (source.Kind != ShaderPreviewProgramKind.Compute &&
                    (plan.Register == "image" || plan.Register == "storage" && plan.Access != ShaderAccess.Read))
                    throw new NotSupportedException($"No writable {plan.Register} binding for {source.Kind}.");
                _slots.Add((stage, plan.Register, checked((int)plan.Slot)),
                    new(input, sampler, checked((int)plan.Count), plan.Access != ShaderAccess.Read));
                key.AppendInt32(input);
                key.AppendInt32(sampler);
            }
        }
        Digest = key.Finish();
    }

    private SourceSlot Resolve(DxbcShaderStage stage, string bank, int slot) =>
        _slots.TryGetValue((stage, bank, slot), out var mapping) ? mapping
            : throw new InvalidDataException($"GLSL {stage} {bank} {slot} has no source binding.");

    internal void Validate(GlDispatchTable gl, GlslTargetProfile profile)
    {
        const uint maxUniformBlocks = 0x8A2F, maxStorageBlocks = 0x90DD, maxImages = 0x8F38, maxComputeTextures = 0x91BC;
        foreach (var group in _slots.GroupBy(static s => s.Key.Item2))
        {
            int limit = group.Key switch
            {
                "uniform" => gl.GetInteger(maxUniformBlocks),
                "storage" => gl.GetInteger(maxStorageBlocks),
                "texture" => gl.GetInteger(GlDispatchTable.GL_MAX_COMBINED_TEXTURE_IMAGE_UNITS),
                "image" => gl.GetInteger(maxImages),
                _ => throw new NotSupportedException($"Unknown OpenGL resource bank {group.Key}.")
            };
            if (group.Sum(static b => (long)b.Value.Count) > limit)
                throw new NotSupportedException($"OpenGL {group.Key} binding count exceeds {limit}.");
            if (group.Key != "texture" || profile.TextureLimits == null) continue;
            foreach (var stage in group.GroupBy(static b => b.Key.Item1))
            {
                int units = stage.Key == DxbcShaderStage.Compute
                    ? gl.GetInteger(maxComputeTextures) : profile.TextureLimits.ForStage(stage.Key);
                if (stage.Sum(static b => (long)b.Value.Count) > units)
                    throw new NotSupportedException($"OpenGL {stage.Key} texture count exceeds {units}.");
            }
        }
    }

    private GlslUniformBufferBinding Uniform(GlslUniformBufferBinding block, int index) => block with
    {
        DxbcSlot = Resolve(block.Stage, "uniform", block.BindingPoint).Input,
        BindingPoint = index
    };

    private GlslStorageBufferBinding Storage(GlslStorageBufferBinding block, int index)
    {
        var source = Resolve(block.Stage, "storage", block.BindingPoint);
        return block with { DxbcSlot = source.Input, IsUnorderedAccess = source.Writable, BindingPoint = index };
    }

    private IReadOnlyList<GlslCombinedSamplerBinding> Textures(IReadOnlyList<GlslCombinedSamplerBinding> uniforms)
    {
        var result = new List<GlslCombinedSamplerBinding>();
        foreach (var sampler in uniforms)
        {
            var source = Resolve(sampler.Stage, "texture", sampler.TextureUnit);
            for (int i = 0; i < source.Count; i++)
                result.Add(sampler with
                {
                    TextureSlot = checked(source.Input + i),
                    SamplerSlot = source.Sampler < 0 ? -1 : checked(source.Sampler + i),
                    GlslUniformName = source.Count == 1 ? sampler.GlslUniformName : $"{sampler.GlslUniformName}[{i}]",
                    TextureUnit = result.Count
                });
        }
        return result;
    }

    internal TranslatedGraphicsProgram Apply(TranslatedGraphicsProgram program) => program with
    {
        UniformBuffers = program.UniformBuffers.Select(Uniform).ToArray(),
        CombinedSamplers = Textures(program.CombinedSamplers),
        StorageBuffers = program.StorageBuffers.Select(Storage).ToArray()
    };

    internal TranslatedComputeProgram Apply(TranslatedComputeProgram program) => program with
    {
        UniformBuffers = program.UniformBuffers.Select(Uniform).ToArray(),
        CombinedSamplers = Textures(program.CombinedSamplers),
        StorageBuffers = program.StorageBuffers.Select(Storage).ToArray(),
        Images = program.Images.Select(image => image with
        {
            DxbcUavSlot = Resolve(DxbcShaderStage.Compute, "image", image.ImageUnit).Input
        }).ToArray()
    };
}
