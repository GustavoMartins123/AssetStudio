using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services;

internal sealed record FragmentAttachments(int[] Locations, int Extent, bool Depth, bool Coverage, bool DualSource)
{
    internal int Count => Locations.Length;

    internal void Validate(int available)
    {
        if (DualSource)
            throw new NotSupportedException("Dual-source blending requires a separate blend source at the same location.");
        if (Extent > available)
            throw new NotSupportedException($"Fragment output requires {Extent} color attachments, available {available}.");
    }
}

internal static class PreviewSpirv
{
    internal readonly record struct QueryKey(ShaderContentDigest Content, string Name, ShaderStageKind Stage, ShaderContentDigest Values);

    internal static long ModuleBytes(SpirvProgram program) => ShaderContentDigest.ByteSize + program.EstimatedBytes;
    internal static long QueryBytes(ShaderQuery query) =>
        Unsafe.SizeOf<QueryKey>() + SpirvResidency.Text(query.Entry.Name) + SpirvResidency.Query(query);

    internal static bool IsModule(ReadOnlySpan<byte> data) =>
        data.Length >= sizeof(uint) && BinaryPrimitives.ReadUInt32LittleEndian(data) is 0x07230203 or 0x03022307;

    internal static void Prepare(ShaderPreparationContext context)
    {
        for (int i = 0; i < context.Operations.Count; i++)
        {
            if (context.Operations[i] is not ShaderPreviewDraw draw || !IsModule(draw.Pass.Vertex.Bytecode))
                continue;
            context.CancellationToken.ThrowIfCancellationRequested();
            var pass = PrepareSamplers(draw.Pass);
            if (!ReferenceEquals(pass, draw.Pass))
                context.Operations[i] = draw with { Pass = pass };
            ValidatePass(pass);
            var route = GraphicsRouting.Current;
            var decision = route.Decide(true, available: route.Backend ?? ShaderPreviewRendererFactory.Default.PreferredBackend).EnsureSupported();
            if (route.LegacySource)
            {
                OpenGlSpirvSource.Emit(pass.Vertex, ShaderPreviewProgramKind.Vertex, ShaderArtifactShareHub.Default);
                context.CancellationToken.ThrowIfCancellationRequested();
                OpenGlSpirvSource.Emit(pass.Fragment, ShaderPreviewProgramKind.Pixel, ShaderArtifactShareHub.Default);
            }
            string mode = !decision.Translate ? "native Vulkan program selected" :
                decision.Backend == ShaderPreviewBackendKind.OpenGL ? "GLSL 4.50 requested" : "HLSL SM5 requested";
            context.Diagnostics.RecordDiagnostic("shader.spirv", "SPIR-V",
                $"{pass.ShaderName} {pass.LightMode} [{string.Join(", ", pass.Keywords)}] {pass.Vertex.EntryPoint}/{pass.Fragment.EntryPoint} – {mode}.",
                ShaderPreparationDiagnosticSeverity.Info, pass.PassName);
        }
    }

    private static LegacyShaderPreviewPass PrepareSamplers(LegacyShaderPreviewPass pass)
    {
        var vertex = PrepareSamplers(pass.Vertex, ShaderPreviewProgramKind.Vertex);
        var fragment = PrepareSamplers(pass.Fragment, ShaderPreviewProgramKind.Pixel);
        var hull = pass.Hull == null ? null : PrepareSamplers(pass.Hull, ShaderPreviewProgramKind.Hull);
        var domain = pass.Domain == null ? null : PrepareSamplers(pass.Domain, ShaderPreviewProgramKind.Domain);
        var geometry = pass.Geometry == null ? null : PrepareSamplers(pass.Geometry, ShaderPreviewProgramKind.Geometry);
        return ReferenceEquals(vertex, pass.Vertex) && ReferenceEquals(fragment, pass.Fragment) &&
            ReferenceEquals(hull, pass.Hull) && ReferenceEquals(domain, pass.Domain) && ReferenceEquals(geometry, pass.Geometry)
            ? pass : pass with { Vertex = vertex, Fragment = fragment, Hull = hull, Domain = domain, Geometry = geometry };
    }

    internal static ShaderPreviewStage PrepareSamplers(ShaderPreviewStage stage, ShaderPreviewProgramKind kind)
    {
        if (!IsModule(stage.Bytecode) || !Array.Exists(stage.Textures, t => t.SamplerSlot == -1))
            return stage;

        // Unity records -1 when the sampler is part of a combined Vulkan descriptor.
        // Bind the material's own sampler at that address only for OpTypeSampledImage.
        var info = Resolve(stage, kind).Interface;
        ShaderPreviewTextureBinding[]? textures = null;
        for (int i = 0; i < stage.Textures.Length; i++)
        {
            var texture = stage.Textures[i];
            if (texture.SamplerSlot != -1 || texture.Slot < 0 || stage.InlineSamplers.Any(s => s.Slot == texture.Slot))
                continue;
            if (!info.Resources.Any(r => r.Kind == ResourceKind.Combined && r.Usage != ShaderUsage.Declared &&
                    r.Set == texture.DescriptorSet && r.Binding == (texture.Slot & ushort.MaxValue)))
                continue;
            textures ??= (ShaderPreviewTextureBinding[])stage.Textures.Clone();
            textures[i] = texture with { SamplerSlot = texture.Slot };
        }
        return textures == null ? stage : stage with { Textures = textures };
    }

    internal static ShaderQuery Resolve(ShaderPreviewStage stage, ShaderPreviewProgramKind kind,
        IReadOnlyList<PreviewSpecializationConstantOverride>? overrides = null) =>
        Resolve(stage.Bytecode, stage.EntryPoint, kind, ShaderContentDigest.Compute(stage.Bytecode), ShaderArtifactShareHub.Default, overrides);

    internal static ShaderQuery Resolve(byte[] bytes, string name, ShaderPreviewProgramKind kind, ShaderContentDigest digest,
        IShaderArtifactShareHub hub, IReadOnlyList<PreviewSpecializationConstantOverride>? overrides = null)
    {
        var model = kind switch
        {
            ShaderPreviewProgramKind.Vertex => ShaderStageKind.Vertex,
            ShaderPreviewProgramKind.Pixel => ShaderStageKind.Fragment,
            ShaderPreviewProgramKind.Geometry => ShaderStageKind.Geometry,
            ShaderPreviewProgramKind.Hull => ShaderStageKind.Hull,
            ShaderPreviewProgramKind.Domain => ShaderStageKind.Domain,
            ShaderPreviewProgramKind.Compute => ShaderStageKind.Compute,
            _ => throw new NotSupportedException($"Unsupported shader stage {kind}.")
        };
        var valuesDigest = ShaderContentDigest.Zero;
        Dictionary<uint, ulong>? values = null;
        if (overrides is { Count: > 0 })
        {
            using var builder = ShaderDigestBuilder.Create();
            values = new(overrides.Count);
            foreach (var item in overrides.OrderBy(o => o.ConstantId))
            {
                if (!values.TryAdd(item.ConstantId, item.RawBits))
                    throw new InvalidDataException($"Duplicate specialization {item.ConstantId}.");
                builder.AppendUInt32(item.ConstantId);
                builder.AppendUInt64(item.RawBits);
            }
            valuesDigest = builder.Finish();
        }

        var key = new QueryKey(digest, name, model, valuesDigest);
        var queries = hub.GetOrCreateCache<QueryKey, ShaderQuery>("preview.spirv.selection");
        if (queries.TryGet(key, out var resident))
            return resident;
        return queries.GetOrAdd(key, k =>
        {
            var modules = hub.GetOrCreateCache<ShaderContentDigest, SpirvProgram>("preview.spirv.modules");
            var program = modules.GetOrAdd(digest, _ => Require(SpirvProgram.Read(bytes)), ModuleBytes);
            if (program.IsPartial)
                throw new NotSupportedException($"Incomplete SPIR-V inspection of {model} '{name}' cannot be used for execution.");
            return Require(program.Select(k.Name, k.Stage.ToSpirv(), values));
        }, QueryBytes);
    }

    internal static T Require<T>(ShaderResult<T> result) where T : class
    {
        if (result.Error is { } error)
        {
            string message = $"SPIR-V {error.Status} {error.Entry} {error.Stage} {error.Target} (word {error.Word}, op {error.Opcode}): {error.Message}";
            if (error.Status is ShaderStatus.Unsupported or ShaderStatus.Limit)
                throw new NotSupportedException(message);
            throw new InvalidDataException(message);
        }
        return result.Value;
    }

    internal static FragmentAttachments Attachments(ShaderInterface shader)
    {
        var colors = new SortedSet<int>();
        bool depth = false, coverage = false, dual = false;
        foreach (var output in shader.Outputs)
        {
            if (output.Usage == ShaderUsage.Declared)
                continue;
            if (output.BuiltIn is { } builtin)
            {
                depth |= builtin == 22;
                coverage |= builtin == 20;
                continue;
            }
            if (output.Location is not { } loc || loc >= int.MaxValue || output.Index is > 1)
                throw new InvalidDataException($"Invalid fragment output %{output.Id}.");
            dual |= output.Index == 1;
            colors.Add((int)loc);
        }
        return new(colors.ToArray(), colors.Count == 0 ? 0 : colors.Max + 1, depth, coverage, dual);
    }

    internal static IReadOnlyList<PreviewRenderTargetBlendDesc>? MaskUnusedColors(PreviewGraphicsPipelineDesc desc, FragmentAttachments outputs)
    {
        var state = desc.State;
        var source = desc.ColorTargetBlends ?? state.ColorTargetBlends;
        if (desc.EffectiveColorTargetCount == outputs.Count)
            return source;
        var global = new PreviewRenderTargetBlendDesc(state.Blend, state.Source, state.Destination,
            state.SourceAlpha, state.DestinationAlpha, state.Operation, state.AlphaOperation, state.ColorMask);
        var masks = new PreviewRenderTargetBlendDesc[desc.EffectiveColorTargetCount];
        for (int index = 0; index < masks.Length; index++)
        {
            var blend = source != null && index < source.Count ? source[index] : global;
            masks[index] = Array.BinarySearch(outputs.Locations, index) < 0 ? blend with { ColorMask = 0 } : blend;
        }
        return masks;
    }

    internal static bool? UsesNormal(ShaderInterface shader, IReadOnlyDictionary<int, int>? channels)
    {
        bool uncertain = false;
        foreach (var input in shader.Inputs)
        {
            if (input.BuiltIn.HasValue || input.Usage == ShaderUsage.Declared)
                continue;
            int? channel = Channel(input, channels);
            if (channel is 1 && input.Usage == ShaderUsage.Used)
                return true;
            uncertain |= channel is null or 1;
        }
        return uncertain ? null : false;
    }

    private static int? Channel(ShaderVariable input, IReadOnlyDictionary<int, int>? channels)
    {
        if (input.Location is not { } loc || loc > int.MaxValue)
            return null;
        if (channels != null)
            return channels.TryGetValue((int)loc, out int channel) ? channel : null;

        ReadOnlySpan<char> semantic = input.Name.AsSpan();
        if (semantic.StartsWith("in_", StringComparison.OrdinalIgnoreCase) ||
            semantic.StartsWith("vs_", StringComparison.OrdinalIgnoreCase))
            semantic = semantic[3..];
        else if (semantic.StartsWith("a_", StringComparison.OrdinalIgnoreCase))
            semantic = semantic[2..];
        int index = 0;
        if (semantic.Length > 0 && char.IsAsciiDigit(semantic[^1]))
        {
            index = semantic[^1] - '0';
            semantic = semantic[..^1];
        }
        if (semantic.Equals("TEXCOORD", StringComparison.OrdinalIgnoreCase) && index < 8)
            return 4 + index;
        if (index != 0)
            return null;
        if (semantic.Equals("POSITION", StringComparison.OrdinalIgnoreCase)) return 0;
        if (semantic.Equals("NORMAL", StringComparison.OrdinalIgnoreCase)) return 1;
        if (semantic.Equals("TANGENT", StringComparison.OrdinalIgnoreCase)) return 2;
        if (semantic.Equals("COLOR", StringComparison.OrdinalIgnoreCase)) return 3;
        if (semantic.Equals("BLENDWEIGHT", StringComparison.OrdinalIgnoreCase) ||
            semantic.Equals("BLENDWEIGHTS", StringComparison.OrdinalIgnoreCase)) return 12;
        if (semantic.Equals("BLENDINDICES", StringComparison.OrdinalIgnoreCase)) return 13;
        return null;
    }

    internal static PreviewVertexAttribute[] Attributes(ShaderInterface shader, IReadOnlyDictionary<int, int>? channels,
        bool usesSecondaryUv, bool uiElements)
    {
        var attrs = new SortedDictionary<int, PreviewVertexAttribute>();
        var lanes = new Dictionary<int, uint>();
        foreach (var v in shader.Inputs)
        {
            if (v.BuiltIn.HasValue || v.Usage == ShaderUsage.Declared)
                continue;
            int channel = Channel(v, channels)
                ?? throw new InvalidDataException($"No mesh channel is known for vertex input %{v.Id} at location {v.Location}.");
            if (channel is < 0 or > 13 || v.Width != 32 || v.Components is < 1 or > 4 ||
                v.Component is > 3 || v.Scalar is not ("uint" or "int" or "float") ||
                (channel != 13 && v.Scalar != "float"))
                throw new NotSupportedException($"Vertex channel {channel} cannot supply {v.Scalar}{v.Width} at location {v.Location}.");
            int loc = checked((int)v.Location!.Value);
            int first = (int)(v.Component ?? 0);
            int required = first + v.Components;
            if (required > 4)
                throw new NotSupportedException($"Vertex input %{v.Id} crosses a location boundary.");
            uint mask = ((1u << v.Components) - 1) << first;
            uint occupied = lanes.GetValueOrDefault(loc);
            if ((occupied & mask) != 0)
                throw new InvalidDataException($"Overlapping vertex components at location {loc}.");
            lanes[loc] = occupied | mask;
            var (name, index) = channel switch
            {
                0 => ("POSITION", 0), 1 => ("NORMAL", 0), 2 => ("TANGENT", 0), 3 => ("COLOR", 0),
                12 => ("BLENDWEIGHT", 0), 13 => ("BLENDINDICES", 0),
                _ => ("TEXCOORD", channel - 4)
            };
            int offset = channel switch
            {
                5 when !usesSecondaryUv && !uiElements => 64,
                13 when v.Scalar == "float" => 224,
                _ => channel * 16
            };
            var format = v.Scalar == "float" ? PreviewVertexAttributeFormat.Float : PreviewVertexAttributeFormat.UInt32;
            var attr = new PreviewVertexAttribute(name, index, offset, required, format)
            {
                Location = loc, Signed = v.Scalar == "int"
            };
            if (attrs.TryGetValue(loc, out var previous))
            {
                if (previous with { ComponentCount = required } != attr)
                    throw new NotSupportedException($"Location {loc} requires incompatible vertex streams.");
                attr = attr with { ComponentCount = Math.Max(previous.ComponentCount, required) };
            }
            attrs[loc] = attr;
        }
        return attrs.Values.ToArray();
    }

    internal static void Link(ShaderInterface producer, ShaderInterface consumer)
    {
        foreach (var input in consumer.Inputs)
        {
            if (input.BuiltIn.HasValue || input.Usage == ShaderUsage.Declared)
                continue;
            if (!input.Location.HasValue || !producer.Outputs.Any(o => o.Usage != ShaderUsage.Declared && !o.BuiltIn.HasValue &&
                o.Location == input.Location && (o.Component ?? 0) == (input.Component ?? 0) &&
                o.Scalar == input.Scalar && o.Width == input.Width && o.Components == input.Components))
                throw new InvalidDataException($"No compatible {producer.Entry.Stage} output for {consumer.Entry.Stage} location {input.Location}, component {input.Component ?? 0}.");
        }
    }

    internal static void ValidatePass(LegacyShaderPreviewPass pass,
        IReadOnlyList<PreviewSpecializationConstantOverride>? overrides = null)
    {
        if (!IsModule(pass.Vertex.Bytecode) && !IsModule(pass.Fragment.Bytecode) &&
            pass.Geometry == null && pass.Hull == null && pass.Domain == null)
            return;
        ShaderInterface? previous = null;
        void Check(ShaderPreviewStage? stage, ShaderPreviewProgramKind kind)
        {
            if (stage == null)
                return;
            if (!IsModule(stage.Bytecode))
            {
                previous = null;
                return;
            }
            var current = Resolve(stage, kind, overrides).Interface;
            ValidateBindings(stage, current);
            if (previous != null)
                Link(previous, current);
            previous = current;
        }
        Check(pass.Vertex, ShaderPreviewProgramKind.Vertex);
        Check(pass.Hull, ShaderPreviewProgramKind.Hull);
        Check(pass.Domain, ShaderPreviewProgramKind.Domain);
        Check(pass.Geometry, ShaderPreviewProgramKind.Geometry);
        Check(pass.Fragment, ShaderPreviewProgramKind.Pixel);
    }

    internal static void ValidateBindings(ShaderPreviewStage stage, ShaderInterface shader,
        ShaderPreviewComputeKernel? kernel = null)
    {
        foreach (var resource in shader.Resources)
        {
            if (resource.Usage == ShaderUsage.Declared || resource.Kind == ResourceKind.Shared)
                continue;
            if (resource.Binding is not { } binding || binding > ushort.MaxValue || resource.Set is not { } set || set > short.MaxValue)
                throw new NotSupportedException($"No Unity descriptor address for SPIR-V resource %{resource.Id}.");
            int slot = (int)((set << 16) | binding);
            bool writable = stage.Uavs.Any(u => u.DescriptorSet == set && u.Slot == binding) ||
                            kernel?.Outputs.Any(u => u.Slot == slot) == true;
            bool found = resource.Kind switch
            {
                ResourceKind.UniformBuffer => stage.Buffers.Any(b => b.Slot == slot && b.Size >= 0 &&
                    (resource.Layout == null || (ulong)b.Size >= resource.Layout.MinimumSize)),
                ResourceKind.Combined => stage.Textures.Any(t => t.Slot == slot && t.DescriptorSet == set &&
                    (t.SamplerSlot >= 0 || stage.InlineSamplers.Any(s => s.Slot == slot))),
                ResourceKind.Image or ResourceKind.InputAttachment => stage.Textures.Any(t => t.Slot == slot),
                ResourceKind.Sampler => stage.Textures.Any(t => t.SamplerSlot == slot) || stage.InlineSamplers.Any(s => s.Slot == slot),
                ResourceKind.StorageBuffer => writable || (resource.Access == ShaderAccess.Read && stage.StructuredBuffers.Any(b => b.Slot == slot)),
                ResourceKind.StorageImage => writable,
                _ => false
            };
            if (!found)
                throw new NotSupportedException($"Missing or incompatible Unity {resource.Kind} at set {set}, binding {binding} in {shader.Entry.Stage} '{shader.Entry.Name}'. Textures: {string.Join(", ", stage.Textures.Select(t => $"{t.Name}@{t.Slot}/s{t.SamplerSlot}"))}.");
        }
    }
}
