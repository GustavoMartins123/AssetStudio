using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

internal enum InspectionOutput { Reflection, Original, Disassembly, Glsl, GlslEs, Hlsl, Msl, Diagnostics, Report, ResourceMap, GlslEs300, ShaderLab }

internal sealed record InspectionSymbol(string Label, int Offset, int Length);

internal sealed record InspectionDocument(string Text, string Profile, string Extension,
    IReadOnlyList<InspectionSymbol> Symbols, bool Generated = false);

internal sealed record InspectionResult(
    IReadOnlyList<string> Entries, string? Entry, InspectionDocument? Document, string? Diagnostic);

internal sealed partial class ShaderInspectionService(IShaderArtifactShareHub hub)
{
    private readonly record struct ModuleKey(ShaderContentDigest Digest, ShaderIrFormat Format, bool UnityCompute);
    private readonly record struct TextKey(PreviewSpirv.QueryKey Query, ShaderTarget Target, string Generator, GlslEsProfile EsProfile);

    internal const string GeneratorId = "assetstudio-source-v4";
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SingleFlightCache<ShaderContentDigest, SpirvProgram> _programs =
        hub.GetOrCreateCache<ShaderContentDigest, SpirvProgram>("preview.spirv.modules");
    private readonly SingleFlightCache<ModuleKey, ShaderContentDigest> _converted =
        hub.GetOrCreateCache<ModuleKey, ShaderContentDigest>("inspect.converted");
    private readonly SingleFlightCache<ModuleKey, (ShaderContentDigest Digest, SpirvProgram Program)> _converting =
        hub.GetOrCreateCache<ModuleKey, (ShaderContentDigest, SpirvProgram)>("inspect.converting");
    private readonly SingleFlightCache<PreviewSpirv.QueryKey, ShaderQuery> _queries =
        hub.GetOrCreateCache<PreviewSpirv.QueryKey, ShaderQuery>("preview.spirv.selection");
    private readonly SingleFlightCache<TextKey, GeneratedShader> _text = hub.GetOrCreateCache<TextKey, GeneratedShader>("inspect.sources");

    internal long Reads => _programs.Misses;
    internal long Reflections => _queries.Misses;
    internal long Emissions => _text.Misses;
    internal long EstimatedBytes => _programs.ApproximateBytes + _queries.ApproximateBytes +
        _text.ApproximateBytes + _converted.ApproximateBytes;

    internal InspectionResult Inspect(InspectionInput input, InspectionOutput output, string? entry, CancellationToken token,
        IReadOnlyDictionary<uint, ulong>? overrides = null)
    {
        token.ThrowIfCancellationRequested();
        if (output == InspectionOutput.Original)
            return new([], entry, Original(input), null);
        if (output == InspectionOutput.Disassembly)
            return new([], entry, Disassembly(input, token), null);
        if (output == InspectionOutput.Report)
            return new([], entry, ExecutionReport(input, entry, GraphicsRouting.Current, token), null);

        if (input.Stage is not { } stage)
            throw new NotSupportedException("No compiled stage is available.");
        var key = new ModuleKey(ShaderContentDigest.Compute(input.Bytes.Span), input.Format, input.Kernel != null);
        // A shared factory has no caller-owned token. Cancellation detaches only this consumer.
        var (digest, module) = input.Format == ShaderIrFormat.SpirV && PreviewSpirv.IsModule(input.Bytes.Span)
            ? (key.Digest, _programs.GetOrAdd(key.Digest, content => ReadNative(input, content), PreviewSpirv.ModuleBytes))
            : ConvertOnce(input, key);
        token.ThrowIfCancellationRequested();
        string[] entries = module.Entries.Where(e => e.Stage == stage.ToSpirv()).Select(static e => e.Name).ToArray();
        if (entries.Length == 0)
            return new(entries, null, null, $"No {input.Stage} entry in {input.Label}.");
        string? chosen = entry;
        if (chosen is null && input.Format == ShaderIrFormat.SpirV)
        {
            if (input.Kernel != null && entries.Contains(input.Kernel.KernelName, StringComparer.Ordinal))
                chosen = input.Kernel.KernelName;
            else if (input.Kernel is null && !string.IsNullOrEmpty(input.Entry))
                chosen = input.Entry;
        }
        if (chosen is null && entries.Length == 1)
            chosen = entries[0];
        if (chosen is null || !entries.Contains(chosen, StringComparer.Ordinal))
            return new(entries, null, null, $"Select a {input.Stage} entry ({string.Join(", ", entries)}).");

        try
        {
            overrides ??= input.Overrides?.ToDictionary(static o => o.ConstantId, static o => o.RawBits);
            var queryKey = new PreviewSpirv.QueryKey(digest, chosen, stage, SpecializationDigest(overrides));
            var query = module.IsPartial
                ? module.Select(chosen, stage.ToSpirv(), overrides, token).Value
                : _queries.GetOrAdd(queryKey, _ => module.Select(chosen, stage.ToSpirv(), overrides).Value, PreviewSpirv.QueryBytes);
            token.ThrowIfCancellationRequested();
            var document = output switch
            {
                InspectionOutput.Reflection => Reflect(input, query, token),
                InspectionOutput.Diagnostics => DiagnosticDocument(input, query),
                InspectionOutput.ResourceMap => ResourceMap(input, query, token),
                _ => Generate(input, query, queryKey, Target(output), token,
                    output == InspectionOutput.GlslEs300 ? GlslEsProfile.Es300 : GlslEsProfile.Es310)
            };
            token.ThrowIfCancellationRequested();
            return new(entries, chosen, document, null);
        }
        catch (ShaderFault fault)
        {
            return new(entries, chosen, null, JsonSerializer.Serialize(fault.Issue, Json));
        }
    }

    private static SpirvProgram ReadNative(InspectionInput input, ShaderContentDigest digest)
    {
        if (input.Metadata is { ParsedModule: { } weak } metadata && weak.TryGetTarget(out var parsed)
            && ShaderContentDigest.ReadFrom(metadata.ParsedDigest.Span) == digest)
            return parsed;
        return SpirvProgram.Read(input.Bytes.Span).Value;
    }

    private (ShaderContentDigest, SpirvProgram) ConvertOnce(InspectionInput input, ModuleKey key)
    {
        if (_converted.TryGet(key, out var digest) && _programs.TryGet(digest, out var module))
            return (digest, module);
        // Only the digest survives here. Evicting the module releases its parser buffers.
        return _converting.GetOrAddConditional(key, k =>
        {
            if (_converted.TryGet(k, out var existing) && _programs.TryGet(existing, out var cached))
                return (false, (existing, cached));
            var converted = Read(input, k.Digest);
            _converted.GetOrAdd(k, _ => converted.Item1, static _ => ShaderContentDigest.ByteSize + Unsafe.SizeOf<ModuleKey>());
            return (false, converted);
        }, out _, out _);
    }

    private (ShaderContentDigest, SpirvProgram) Read(InspectionInput input, ShaderContentDigest digest)
    {
        // Offline inspection describes the source interface. The device still has
        // to advertise these features before the preview can create a pipeline.
        var profile = VulkanShaderTargetProfile.DefaultVulkan11 with
        {
            SupportsShaderOutputLayer = true,
            SupportsShaderOutputViewportIndex = true,
            SupportsGeometryShader = true,
            SupportsTessellationShader = true,
            SupportsFragmentStoresAndAtomics = true
        };
        switch (input.Format)
        {
            case ShaderIrFormat.SpirV when input.Kernel != null:
                if (!ComputeShaderInspector.TryDecodeSpirVPayload(input.Bytes.Span, input.Kernel.TargetRenderer,
                        out byte[] bytes, out _, out var error))
                    throw new InvalidDataException(error);
                return AddModule(bytes);
            case ShaderIrFormat.SpirV:
                throw new InvalidDataException("Invalid SPIR-V magic.");
            case ShaderIrFormat.Dxbc:
                var dxbc = DxbcProgramCache.GetOrParse(hub, input.Bytes.Span, digest);
                return AddModule(VulkanDxbcToSpirVTranslator.Translate(dxbc, profile));
            case ShaderIrFormat.Dxil:
                return AddModule(DxilToSpirVTranslator.Translate(input.Bytes.Span, profile));
            default:
                throw new NotSupportedException($"No SPIR-V ingestion for {input.Label}.");
        }
    }

    private (ShaderContentDigest, SpirvProgram) AddModule(byte[] bytes)
    {
        var digest = ShaderContentDigest.Compute(bytes);
        return (digest, _programs.GetOrAdd(digest, _ => SpirvProgram.Read(bytes).Value, PreviewSpirv.ModuleBytes));
    }

    private static InspectionDocument Original(InspectionInput input)
    {
        if (input.Source is { } source)
            return new(source, input.Format.ToString(), ".txt", []);
        if (input.Kernel != null && input.Format is ShaderIrFormat.GlslCore or ShaderIrFormat.MetalSource or ShaderIrFormat.Wgsl)
            return new(new UTF8Encoding(false, true).GetString(input.Bytes.Span), input.Format.ToString(), ".txt", []);
        throw new NotSupportedException($"No source text stored for {input.Label}.");
    }

    private static InspectionDocument Disassembly(InspectionInput input, CancellationToken token)
    {
        if (input.Kernel is { } kernel)
        {
            var result = ComputeShaderInspector.DisassembleKernel(kernel, token);
            if (!result.Success)
                throw new NotSupportedException(result.Diagnostic);
            return new(result.Text, result.Format.ToString(), ".asm", []);
        }
        if (input.Format == ShaderIrFormat.Dxbc)
        {
            if (!DxbcDisassembler.TryDisassemble(input.Bytes.Span, out var asm, out var error))
                throw new InvalidDataException(error);
            return new(asm, "DXBC", ".asm", []);
        }
        if (input.Format == ShaderIrFormat.SpirV && input.Metadata is { } stage)
        {
            using var stream = new MemoryStream(stage.Payload, writable: false);
            var module = global::SpirV.Module.ReadFrom(stream);
            var text = new global::SpirV.Disassembler().Disassemble(module, global::SpirV.DisassemblyOptions.Default);
            return new(text, "SPIR-V", ".spvasm", []);
        }
        throw new NotSupportedException($"Disassembly is unavailable for {input.Label}.");
    }

    private static InspectionDocument DiagnosticDocument(InspectionInput input, ShaderQuery query)
    {
        var text = JsonSerializer.Serialize(new
        {
            input.AssetName, input.Variant, input.Stage, input.Format, input.Entry,
            selected = query.Entry.Name, query.Program.Version, query.Program.Bound, query.Program.IsPartial,
            bytes = input.Bytes.Length, read = true, reflected = true, compiled = false, executed = false,
            sourceSpecializations = input.Metadata?.SpecializationConstants,
            diagnostics = input.Kernel?.Diagnostics
        }, Json);
        return new(text, "Diagnostics", ".json", []);
    }

    private static InspectionDocument Reflect(InspectionInput input, ShaderQuery query, CancellationToken token)
    {
        var plans = new Dictionary<ShaderTarget, object>();
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            token.ThrowIfCancellationRequested();
            try { plans.Add(target, query.Bindings(target)); }
            catch (ShaderFault ex) { plans.Add(target, ex.Issue); }
        }
        var text = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, generator = GeneratorId, input.AssetName, input.Variant, input.Format,
            source = input.Metadata is { } meta ? new
            {
                meta.HardwareTier, meta.Keywords, meta.LocalKeywords, meta.GlobalKeywords, meta.ShaderRequirements,
                meta.VertexChannels, meta.SpecializationConstants, meta.Buffers, meta.Textures, meta.StructuredBuffers,
                meta.InlineSamplers, meta.Uavs
            } : null,
            kernel = input.Kernel?.KernelName,
            query.Program.Version, query.Program.IsPartial, query.Interface,
            bindings = plans
        }, Json);
        return new(text, "Reflection v1", ".json", []);
    }

    internal static GeneratedShader GetGenerated(IShaderArtifactShareHub hub, PreviewSpirv.QueryKey key, ShaderQuery query,
        ShaderTarget target, GlslEsProfile esProfile = GlslEsProfile.Es310)
    {
        var cache = hub.GetOrCreateCache<TextKey, GeneratedShader>("inspect.sources");
        return cache.GetOrAdd(new(key, target, GeneratorId, target == ShaderTarget.GlslEs ? esProfile : GlslEsProfile.Es310),
            _ => target == ShaderTarget.GlslEs ? query.EmitGlslEs(esProfile).Value : query.Emit(target).Value,
            shader => Unsafe.SizeOf<TextKey>() + SpirvResidency.Text(query.Entry.Name) + SpirvResidency.Generated(shader));
    }

    private InspectionDocument Generate(InspectionInput input, ShaderQuery query, PreviewSpirv.QueryKey key,
        ShaderTarget target, CancellationToken token, GlslEsProfile esProfile)
    {
        var generated = GetGenerated(hub, key, query, target, esProfile);
        token.ThrowIfCancellationRequested();
        var symbols = new List<InspectionSymbol>();
        foreach (var binding in generated.Bindings)
        {
            if (binding.PairedImageId is not uint image || target is not (ShaderTarget.Glsl or ShaderTarget.GlslEs))
                continue;
            string pair = SourceWriter.CombinedSamplerName(query.Entry.Stage, image, binding.Id);
            int start = IdentifierOffset(generated.Text, pair);
            if (start < 0) continue;
            var origin = query.Interface.Resources.Single(resource => resource.Id == image);
            var (property, evidence, _) = ResolveUnityProperty(input, origin);
            string imageLabel = property ?? origin.Name ?? $"%{image}";
            symbols.Add(new($"{imageLabel} ({evidence}) · {origin.Set}:{origin.Binding} + %{binding.Id} → {pair} ({binding.Register}{binding.Slot})",
                start, pair.Length));
        }
        foreach (var resource in query.Interface.Resources)
        {
            token.ThrowIfCancellationRequested();
            if (generated.Bindings.Any(b => b.Id == resource.Id && b.PairedImageId != null))
                continue;
            if (!generated.Names.TryGetValue(resource.Id, out var name) || name.Length == 0)
                continue;
            int offset = IdentifierOffset(generated.Text, name);
            if (offset < 0)
                continue;
            var (property, evidence, _) = ResolveUnityProperty(input, resource);
            string mapping = string.Join(", ", generated.Bindings.Where(b => b.Id == resource.Id).Select(b => $"{b.Register}{b.Slot}"));
            string origin = property ?? resource.Name ?? $"%{resource.Id}";
            symbols.Add(new($"{origin} ({evidence}) · {resource.Set}:{resource.Binding} · {resource.Kind} {resource.Access} → {name} ({mapping})", offset, name.Length));
        }
        return new(generated.Text, generated.Profile, target switch
        {
            ShaderTarget.Msl => ".metal",
            ShaderTarget.Hlsl => ".hlsl",
            _ => ".glsl"
        }, symbols, Generated: true);
    }

    private static int IdentifierOffset(string text, string name)
    {
        int index = 0;
        while ((index = text.IndexOf(name, index, StringComparison.Ordinal)) >= 0)
        {
            int end = index + name.Length;
            if ((index == 0 || !Identifier(text[index - 1])) && (end == text.Length || !Identifier(text[end])))
                return index;
            index = end;
        }
        return -1;
        static bool Identifier(char ch) => ch == '_' || char.IsAsciiLetterOrDigit(ch);
    }

    private static ShaderTarget Target(InspectionOutput output) => output switch
    {
        InspectionOutput.Glsl => ShaderTarget.Glsl,
        InspectionOutput.GlslEs or InspectionOutput.GlslEs300 => ShaderTarget.GlslEs,
        InspectionOutput.Hlsl => ShaderTarget.Hlsl,
        InspectionOutput.Msl => ShaderTarget.Msl,
        _ => throw new ArgumentOutOfRangeException(nameof(output))
    };

    private static ShaderContentDigest SpecializationDigest(IReadOnlyDictionary<uint, ulong>? values)
    {
        if (values is not { Count: > 0 })
            return default;
        using var digest = ShaderDigestBuilder.Create();
        foreach (var (id, value) in values.OrderBy(static pair => pair.Key))
        {
            digest.AppendUInt32(id);
            digest.AppendUInt64(value);
        }
        return digest.Finish();
    }
}
