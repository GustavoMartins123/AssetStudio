using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

internal sealed record DeviceShaderSource(
    ShaderPreviewStage Stage, ShaderPreviewProgramKind Kind, ShaderIrFormat Format,
    PreviewSpirv.QueryKey Key, ShaderQuery Query, GeneratedShader Generated)
{
    internal ShaderResource Resource(uint id) => Query.Interface.Resources.Single(r => r.Id == id);

    internal int InputSlot(ShaderResource resource)
    {
        if (resource.Binding is not { } binding)
            throw new NotSupportedException($"No upload binding for {resource.Kind} %{resource.Id}.");
        if (Format != ShaderIrFormat.SpirV)
        {
            if (resource.Set is > 0 || SpirVDescriptorBindings.DecodeD3DStageIndex(checked((int)binding)) != (int)Kind)
                throw new NotSupportedException($"Unexpected register space or stage in {Format} binding {binding}.");
            return SpirVDescriptorBindings.DecodeD3DSlot((int)binding);
        }
        return Pack(resource.Set ?? 0, binding);
    }

    internal static int Pack(uint set, uint binding)
    {
        if (binding > ushort.MaxValue || set > short.MaxValue)
            throw new NotSupportedException($"Set {set} and binding {binding} cannot fit the preview slot.");
        return (int)(set << 16 | binding);
    }

    internal int SamplerSlot(ShaderResource resource)
    {
        int slot = InputSlot(resource);
        if (resource.Kind != ResourceKind.Combined)
            return slot;
        var texture = Stage.Textures.FirstOrDefault(t => t.DescriptorSet == (resource.Set ?? 0)
            && (t.Slot == slot || t.Slot == resource.Binding));
        if (texture is null || texture.SamplerSlot < 0)
            return slot;
        return texture.SamplerSlot;
    }

    internal PreviewVertexAttribute[] VertexInputs(PreviewGraphicsPipelineDesc desc, IShaderArtifactShareHub hub)
    {
        var inputs = new List<PreviewVertexAttribute>();
        var signature = Format switch
        {
            ShaderIrFormat.Dxbc => DxbcProgramCache.GetOrParse(hub, Stage.Bytecode, ShaderContentDigest.Compute(Stage.Bytecode)).Inputs,
            ShaderIrFormat.Dxil => DxilContainerParser.Parse(Stage.Bytecode).InputSignatures,
            _ => null
        };
        foreach (var input in Query.Interface.Inputs)
        {
            if (input.BuiltIn.HasValue || input.Usage == ShaderUsage.Declared)
                continue;
            int location = checked((int)(input.Location ?? throw new InvalidDataException("Vertex input without a location.")));
            var semantic = signature?.FirstOrDefault(s => s.Register == location);
            var candidates = desc.VertexAttributes.Where(a => a.Location == location || a.Location == null &&
                a.SemanticIndex == (semantic?.SemanticIndex ?? (uint)location) &&
                string.Equals(a.SemanticName, semantic?.SemanticName ?? "TEXCOORD", StringComparison.OrdinalIgnoreCase));
            var attributes = candidates.ToArray();
            if (attributes.Length != 1)
                throw new InvalidDataException($"The mesh does not uniquely supply vertex location {location}.");
            var a = attributes[0];
            // A DX register can be represented by a float4 in the intermediate module
            // even when the input assembler supplies only xy. Use the source signature
            // to determine the actual number of components fetched from the vertex.
            int required = semantic == null ? checked(input.Components + (int)(input.Component ?? 0))
                : System.Numerics.BitOperations.Log2((uint)semantic.Mask) + 1;
            int width = a.Format == PreviewVertexAttributeFormat.Unorm8 ? 1 : sizeof(float);
            if (semantic is { Mask: 0 } || a.ComponentCount < required || a.ComponentCount > 4 ||
                a.ByteOffset < 0 || a.InputSlot == 0 && (long)a.ByteOffset + a.ComponentCount * width > desc.VertexStride ||
                (input.Scalar == "float" ? a.Format is not (PreviewVertexAttributeFormat.Float or PreviewVertexAttributeFormat.Unorm8) :
                    a.Format != PreviewVertexAttributeFormat.UInt32 || a.Signed != (input.Scalar == "int")))
                throw new InvalidDataException($"The mesh format does not match vertex location {location}.");
            inputs.Add(a with { Location = location });
        }
        return inputs.ToArray();
    }
}

internal sealed partial class ShaderInspectionService
{
    internal DeviceShaderSource PrepareDeviceShader(ShaderPreviewStage stage, ShaderPreviewProgramKind kind,
        ShaderTarget target, IReadOnlyList<PreviewSpecializationConstantOverride>? pipeline = null,
        PreviewNativeShaderStage? native = null, GlslEsProfile esProfile = GlslEsProfile.Es310)
    {
        var bytes = native?.Bytecode ?? stage.Bytecode;
        var format = PreviewSpirv.IsModule(bytes) ? ShaderIrFormat.SpirV : MultiIrShaderExtractor.DetectDxContainerFormat(bytes);
        var model = kind switch
        {
            ShaderPreviewProgramKind.Pixel => ShaderStageKind.Fragment,
            ShaderPreviewProgramKind.Vertex => ShaderStageKind.Vertex,
            ShaderPreviewProgramKind.Compute => ShaderStageKind.Compute,
            ShaderPreviewProgramKind.Hull => ShaderStageKind.Hull,
            ShaderPreviewProgramKind.Domain => ShaderStageKind.Domain,
            ShaderPreviewProgramKind.Geometry => ShaderStageKind.Geometry,
            _ => throw new NotSupportedException($"Unsupported preview stage {kind}.")
        };
        if (format is not (ShaderIrFormat.Dxbc or ShaderIrFormat.Dxil or ShaderIrFormat.SpirV))
            throw new NotSupportedException($"No {target} conversion for {native?.IrFormat.ToString() ?? format.ToString()} {kind}.");
        var input = new InspectionInput("", "", model, format, bytes, native?.EntryPoint ?? stage.EntryPoint);
        var content = ShaderContentDigest.Compute(bytes);
        try
        {
            var (digest, program) = format == ShaderIrFormat.SpirV
                ? (content, _programs.GetOrAdd(content, d => ReadNative(input, d), PreviewSpirv.ModuleBytes))
                : ConvertOnce(input, new ModuleKey(content, format, false));
            if (program.IsPartial)
                throw new NotSupportedException($"Cannot execute a partially inspected {kind} module.");
            var entry = format == ShaderIrFormat.SpirV ? input.Entry : null;
            if (string.IsNullOrEmpty(entry))
                entry = PreviewSpirv.Require(program.Select(null, model.ToSpirv())).Entry.Name;
            var values = Specializations(pipeline, native?.SpecializationConstants);
            var key = new PreviewSpirv.QueryKey(digest, entry, model, SpecializationDigest(values));
            var query = _queries.GetOrAdd(key, _ => PreviewSpirv.Require(program.Select(entry, model.ToSpirv(), values)),
                PreviewSpirv.QueryBytes);
            var source = GetGenerated(hub, key, query, target, esProfile);
            return new(ReferenceEquals(bytes, stage.Bytecode) ? stage : stage with { Bytecode = bytes }, kind, format, key, query, source);
        }
        catch (ShaderFault error)
        {
            throw new NotSupportedException($"{format} {kind} to {target}, {input.Entry}, op {error.Issue.Opcode}, word {error.Issue.Word}: {error.Message}", error);
        }
    }

    private static Dictionary<uint, ulong>? Specializations(IReadOnlyList<PreviewSpecializationConstantOverride>? pipeline,
        IReadOnlyList<PreviewSpecializationConstantOverride>? stage)
    {
        if (pipeline is not { Count: > 0 } && stage is not { Count: > 0 })
            return null;
        var values = new Dictionary<uint, ulong>();
        if (pipeline != null)
            foreach (var item in pipeline)
                if (!values.TryAdd(item.ConstantId, item.RawBits))
                    throw new InvalidDataException($"Duplicate pipeline specialization {item.ConstantId}.");
        if (stage != null)
        {
            var seen = new HashSet<uint>();
            foreach (var item in stage)
            {
                if (!seen.Add(item.ConstantId))
                    throw new InvalidDataException($"Duplicate stage specialization {item.ConstantId}.");
                values[item.ConstantId] = item.RawBits;
            }
        }
        return values;
    }
}
