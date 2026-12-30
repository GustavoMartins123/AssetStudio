using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

internal sealed partial class ShaderInspectionService
{
    // This report must also work for an unsupported source format or a failed translation.
    // The last pipeline on the device can belong to a different material or pass.
    internal static InspectionDocument ExecutionReport(InspectionInput input, string? entry,
        GraphicsRoute route, CancellationToken token, string? inspectionProfile = null, string? probe = null)
    {
        token.ThrowIfCancellationRequested();
        string content = ShaderContentDigest.Compute(input.Bytes.Span).ToString();
        var execution = route.LastExecution;
        var (program, stage, reason) = ResolveIdentity(input with { Entry = entry ?? input.Entry }, route);
        var match = program != null && stage != null && (route.Backend ?? execution?.Backend) is { } backend
            ? route.Executions.Find(backend, program, stage) : null;
        var text = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            generator = GeneratorId,
            inspection = new
            {
                input.AssetName, input.MaterialName, input.Variant, input.Stage, input.Format,
                entry = entry ?? input.Entry, contentSha256 = content, profile = inspectionProfile,
                subShaderIndex = input.Program?.SubShaderIndex, passIndex = input.Program?.PassIndex,
                passName = input.Program?.PassName, lightMode = input.Program?.LightMode,
                platform = input.Program?.Platform, hardwareTier = input.Metadata?.HardwareTier,
                keywords = input.Program?.Keywords ?? input.Metadata?.Keywords ?? input.Kernel?.Keywords,
                kernel = input.Kernel?.KernelName,
                uniqueVariantIndex = input.Kernel?.UniqueVariantIndex,
                sourceSpecializations = input.Metadata?.SpecializationConstants,
                overrides = input.Overrides?.OrderBy(static value => value.ConstantId)
                    .Select(static value => new { value.ConstantId, value.Type, value.RawBits })
            },
            request = new { route.RequestedBackend, route.Backend, route.Policy, route.Generation, route.Error },
            selectedProgram = new { program, stage, reason },
            lastExecution = execution, matchingProgram = match,
            sameProgram = execution is null || program is null ? (bool?)null :
                execution.Program == program && execution.Stage == stage,
            sameProfile = match is null || inspectionProfile is null ? (bool?)null :
                MatchesProfile(inspectionProfile, match),
            pipelineTest = probe
        }, Json);
        token.ThrowIfCancellationRequested();
        return new(text, "Execution v1", ".json", []);
    }

    private static bool MatchesProfile(string source, ShaderExecutionRecord record) => source switch
    {
        "GLSL 4.50" => record.Translated && record.Profile == "GLSL 450",
        "ps_5_0" or "vs_5_0" or "cs_5_0" => record.Translated && record.Profile == "HLSL SM5 → DXBC",
        _ => string.Equals(record.Profile, source, StringComparison.Ordinal)
    };

    private static (string? Program, string? Stage, string? Reason) ResolveIdentity(InspectionInput input, GraphicsRoute route)
    {
        var backend = route.Backend ?? route.LastExecution?.Backend;
        if (backend == null) return (null, null, route.Error);
        try
        {
            var signature = input.Stage == ShaderStageKind.Compute
                ? DevicePipelineRoute.Compute(route, backend.Value, ShaderInspectionProbe.Compute(input))
                : DevicePipelineRoute.Graphics(route, backend.Value, ShaderInspectionProbe.Graphics(input, forProbe: false));
            return (signature.Program, signature.Stage, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or NotSupportedException
            or ShaderFault or ArgumentException or OverflowException)
        {
            return (null, null, ex.Message);
        }
    }

    private static InspectionDocument ResourceMap(InspectionInput input, ShaderQuery query, CancellationToken token)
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
            schemaVersion = 1, generator = GeneratorId, input.AssetName, input.MaterialName, input.Variant,
            input.Stage, entry = query.Entry.Name, query.Interface.Specializations,
            resources = query.Interface.Resources.Select(resource =>
            {
                token.ThrowIfCancellationRequested();
                return new
                {
                    resource.Id, resource.Name, resource.Set, resource.Binding, resource.Kind,
                    resource.Access, resource.Count, resource.Usage, resource.Layout,
                    image = ImageShape(query, resource),
                    unity = UnityProperty(input, resource)
                };
            }),
            bindings = plans
        }, Json);
        return new(text, "Bindings v1", ".json", []);
    }

    private static object? ImageShape(ShaderQuery query, ShaderResource resource)
    {
        if (resource.Kind is not (ResourceKind.Image or ResourceKind.StorageImage or ResourceKind.Combined
            or ResourceKind.InputAttachment))
            return null;
        uint id = resource.TypeId;
        while (query.Program.Definitions.TryGetValue(id, out var type))
        {
            // SPIR-V 1.6, OpTypeImage inside an optional sampled image or descriptor array.
            if (type.Op is 27 or 28 or 29)
            {
                id = type[1];
                continue;
            }
            if (type.Op != 25) break;
            string dimension = type[2] switch
            {
                0 => "1D", 1 => "2D", 2 => "3D", 3 => "Cube", 4 => "Rect",
                5 => "Buffer", 6 => "SubpassData", _ => type[2].ToString()
            };
            return new { dimension, arrayed = type[4] == 1, multisampled = type[5] == 1, depth = type[3], format = type[7] };
        }
        return null;
    }

    private static (string? Name, string Evidence, int? SamplerSlot) ResolveUnityProperty(InspectionInput input, ShaderResource resource)
    {
        if (resource.Kind is ResourceKind.Combined or ResourceKind.Image or ResourceKind.StorageImage &&
            resource.Set.HasValue && resource.Binding.HasValue && input.Metadata != null)
        {
            ShaderPreviewTextureBinding? match = null;
            foreach (var texture in input.Metadata.Textures)
            {
                if (texture.DescriptorSet != resource.Set || texture.Slot < 0 ||
                    (texture.Slot & ushort.MaxValue) != resource.Binding)
                    continue;
                if (match is not null) return (null, "Ambiguous", null);
                match = texture;
            }
            if (match != null)
                return (match.Name, input.PropertyNames?.Contains(match.Name) == true ? "Confirmed" : "Inferred",
                    match.SamplerSlot < 0 ? null : match.SamplerSlot);
        }
        return resource.Name is { } name && input.PropertyNames?.Contains(name) == true
            ? (name, "Inferred", null) : (null, "Absent", null);
    }

    private static object UnityProperty(InspectionInput input, ShaderResource resource)
    {
        var (property, evidence, samplerSlot) = ResolveUnityProperty(input, resource);
        return new { property, evidence, samplerSlot };
    }
}
