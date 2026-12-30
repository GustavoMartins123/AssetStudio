using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services;

internal sealed record MetalStageSource(ShaderPreviewProgramKind Kind, ShaderQuery Query, GeneratedShader Source)
{
    // Metal feature set tables, Mac family, argument table limits per function.
    internal const int BufferSlots = 31;

    internal static MetalStageSource Select(ShaderPreviewStage stage, ShaderPreviewProgramKind kind,
        IReadOnlyList<PreviewSpecializationConstantOverride>? values = null)
    {
        if (!PreviewSpirv.IsModule(stage.Bytecode))
            throw new NotSupportedException("Direct Metal requires a SPIR-V module.");
        var query = PreviewSpirv.Resolve(stage.Bytecode, stage.EntryPoint, kind,
            ShaderContentDigest.Compute(stage.Bytecode), ShaderArtifactShareHub.Default, values);
        foreach (var resource in query.Interface.Resources)
        {
            if (resource.Usage == ShaderUsage.Declared || resource.Kind == ResourceKind.Shared) continue;
            if (resource.Count != 1 || resource.Set is > 0 || resource.Binding is null ||
                resource.Kind is ResourceKind.PushConstant or ResourceKind.StorageImage or ResourceKind.InputAttachment)
                throw new NotSupportedException($"Metal {kind} cannot bind {resource.Kind} %{resource.Id} at {resource.Set}:{resource.Binding}.");
            if (resource.Kind is ResourceKind.Image or ResourceKind.Combined)
            {
                var type = query.Program.Definition(resource.TypeId);
                if (type.Op == 27) type = query.Program.Definition(type[1]);
                if (type.Op != 25 || type[2] != 1 || type[3] != 0 || type[4] != 0 || type[5] != 0 ||
                    query.Program.Definition(type[1]).Op != 22)
                    throw new NotSupportedException($"Metal %{resource.Id} requires a sampled float 2D texture.");
            }
        }
        var source = PreviewSpirv.Require(query.Emit(ShaderTarget.Msl));
        foreach (var binding in source.Bindings)
        {
            int limit = binding.Register switch
            {
                "buffer" => BufferSlots, "texture" => 128, "sampler" => 16,
                _ => throw new NotSupportedException($"Unsupported Metal register {binding.Register}.")
            };
            if (binding.Slot >= limit || binding.Count != 1)
                throw new NotSupportedException($"Metal {kind} {binding.Register} argument index {binding.Slot} is unavailable.");
        }
        return new(kind, query, source);
    }
}

internal sealed record MetalProgramPlan(MetalStageSource Vertex, MetalStageSource Fragment,
    FragmentAttachments Colors, int VertexBuffer, PreviewGraphicsPipelineDesc Description)
{
    internal static MetalProgramPlan Create(PreviewGraphicsPipelineDesc desc)
    {
        if (desc.Geometry != null || desc.Hull != null || desc.Domain != null || desc.Fragment == null ||
            desc.NativeVertex != null || desc.NativeFragment != null || desc.NativeGeometry != null ||
            desc.NativeHull != null || desc.NativeDomain != null || desc.Multisampled || desc.OutputArraySize != 1)
            throw new NotSupportedException("Metal requires a single-sample SPIR-V vertex and fragment pair.");
        var state = desc.State;
        if (state.Blend || state.ColorMask != 15 || state.Stencil != null || state.Conservative ||
            state.AlphaToMask || state.OffsetUnits != 0 || state.OffsetFactor != 0 || !state.ZClip ||
            desc.ColorTargetBlends != null || state.ColorTargetBlends != null)
            throw new NotSupportedException("Metal preview requires unblended color without stencil, depth bias or clipping overrides.");
        var vertex = MetalStageSource.Select(desc.Vertex, ShaderPreviewProgramKind.Vertex, desc.SpecializationConstants);
        var fragment = MetalStageSource.Select(desc.Fragment, ShaderPreviewProgramKind.Pixel, desc.SpecializationConstants);
        PreviewSpirv.Link(vertex.Query.Interface, fragment.Query.Interface);
        var colors = PreviewSpirv.Attachments(fragment.Query.Interface);
        colors.Validate(8);
        if (colors.Coverage || colors.Extent != desc.EffectiveColorTargetCount ||
            desc.ColorTargetFormats is { } formats && (formats.Count < colors.Extent ||
            colors.Locations.Any(i => formats[i] != PreviewTextureFormat.Rgba8Unorm)))
            throw new NotSupportedException("Metal preview requires RGBA8 slots matching the fragment locations.");
        foreach (var variable in vertex.Query.Interface.Inputs)
        {
            if (variable.BuiltIn != null || variable.Usage == ShaderUsage.Declared) continue;
            if (variable.Location is not uint location || location >= 31 || variable.Component is > 0 ||
                variable.Width != 32 || variable.Scalar != "float" ||
                !desc.VertexAttributes.Any(a => a.Location == location && a.InputSlot == 0 &&
                    a.ComponentCount == variable.Components && a.Format == PreviewVertexAttributeFormat.Float &&
                    a.ByteOffset >= 0 && a.ByteOffset <= desc.VertexStride - a.ComponentCount * sizeof(float)))
                throw new InvalidDataException($"Unsupported Metal vertex layout at location {variable.Location}.");
        }
        int stream = vertex.Source.Bindings.Count(b => b.Register == "buffer");
        if (stream >= MetalStageSource.BufferSlots)
            throw new NotSupportedException("No Metal buffer argument is free for vertex data.");
        return new(vertex, fragment, colors, stream, desc);
    }

    internal bool Depth => Colors.Depth || Description.State.ZWrite || Description.State.ZTest != ShaderPreviewDepth.Off;
}
