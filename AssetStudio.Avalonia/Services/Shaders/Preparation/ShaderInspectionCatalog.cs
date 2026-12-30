using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

internal sealed record InspectionPass(int? SubShader, int? Pass, ShaderCompilerPlatform? Platform, string Label, string? Name = null);

internal sealed record InspectionVariant(string Label, IReadOnlyList<InspectionInput> Stages);

internal sealed record InspectionInput(
    string AssetName, string Variant, ShaderStageKind? Stage, ShaderIrFormat Format,
    ReadOnlyMemory<byte> Bytes, string? Entry, string? Source = null,
    ComputeShaderKernelVariantReport? Kernel = null, ExtractedShaderStageIr? Metadata = null,
    IReadOnlySet<string>? PropertyNames = null, ExtractedMultiIrProgram? Program = null,
    ComputeShaderInspectionReport? ComputeReport = null, string? MaterialName = null,
    IReadOnlyList<PreviewSpecializationConstantOverride>? Overrides = null)
{
    internal string Label => $"{Stage} · {Kernel?.BytecodeFormat.ToString() ?? Format.ToString()} · {Entry}";
}

internal static class ShaderInspectionCatalog
{
    internal static IReadOnlyList<InspectionPass> ListPasses(Shader shader, CancellationToken token)
    {
        if (shader.m_ParsedForm is not { } form)
            return [new(null, null, null, "ShaderLab")];

        var passes = new List<InspectionPass>();
        foreach (var platform in shader.platforms)
        {
            for (int s = 0; s < form.m_SubShaders.Length; ++s)
            {
                var sub = form.m_SubShaders[s];
                for (int p = 0; p < sub.m_Passes.Length; ++p)
                {
                    token.ThrowIfCancellationRequested();
                    var pass = sub.m_Passes[p];
                    if (pass.m_Type != PassType.Normal)
                        continue;
                    passes.Add(new(s, p, platform, $"{platform} · SubShader {s} · Pass {p} {pass.m_State.m_Name}", pass.m_State.m_Name));
                }
            }
        }
        return passes;
    }

    internal static IReadOnlyList<InspectionVariant> Extract(Shader shader, InspectionPass pass, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var programs = MultiIrShaderExtractor.Extract(shader, pass.Platform, pass.SubShader, pass.Pass);
        var properties = shader.m_ParsedForm?.m_PropInfo?.m_Props?
            .Select(static p => p.m_Name).ToHashSet(StringComparer.Ordinal);
        var variants = new List<InspectionVariant>(programs.Count);
        foreach (var program in programs)
        {
            token.ThrowIfCancellationRequested();
            if (program.Stages.Count == 0)
                continue;
            var stages = new InspectionInput[program.Stages.Count];
            string id = $"{program.Platform}_s{program.SubShaderIndex}_p{program.PassIndex}_v{variants.Count}";
            for (int i = 0; i < stages.Length; ++i)
            {
                var stage = program.Stages[i];
                stages[i] = new(program.ShaderName, $"{id}_tier{stage.HardwareTier}", stage.Stage,
                    stage.Format, stage.Payload, stage.EntryPoint, stage.SourceText, Metadata: stage, PropertyNames: properties,
                    Program: program);
            }
            string label = $"#{variants.Count} · {program.PassName} {program.LightMode} · Tier {program.Stages[0].HardwareTier} · {string.Join(' ', program.Keywords)}";
            variants.Add(new(label, stages));
        }
        return variants;
    }

    internal static InspectionInput Compute(string asset, int platformIndex, int parentIndex, ComputeShaderKernelVariantReport kernel)
    {
        ShaderIrFormat format = kernel.BytecodeFormat switch
        {
            ComputeShaderBytecodeFormat.Dxbc => ShaderIrFormat.Dxbc,
            ComputeShaderBytecodeFormat.Dxil => ShaderIrFormat.Dxil,
            ComputeShaderBytecodeFormat.SpirV or ComputeShaderBytecodeFormat.SmolV => ShaderIrFormat.SpirV,
            ComputeShaderBytecodeFormat.MetalMsl => ShaderIrFormat.MetalSource,
            ComputeShaderBytecodeFormat.Glsl => ShaderIrFormat.GlslCore,
            ComputeShaderBytecodeFormat.Wgsl => ShaderIrFormat.Wgsl,
            _ => ShaderIrFormat.Unknown
        };
        string variant = $"{kernel.TargetRenderer}_{platformIndex}_{parentIndex}_{kernel.KernelName}_v{kernel.UniqueVariantIndex}";
        return new(asset, variant, ShaderStageKind.Compute, format, kernel.RawCode, kernel.BytecodeReflection.EntryPoint, Kernel: kernel);
    }

    internal static int MatchVariant(IReadOnlyList<InspectionVariant> variants, ShaderVariantDiagnosticReport? preview)
    {
        if (preview is null)
            return -1;
        int match = -1;
        var keywords = new HashSet<string>(preview.MatchedKeywords, StringComparer.Ordinal);
        for (int i = 0; i < variants.Count; ++i)
        {
            if (variants[i].Stages[0] is { Metadata: { } stage } input &&
                keywords.SetEquals(input.Program?.Keywords ?? stage.Keywords))
            {
                if (match >= 0)
                    return -1;
                match = i;
            }
        }
        return match;
    }
}
