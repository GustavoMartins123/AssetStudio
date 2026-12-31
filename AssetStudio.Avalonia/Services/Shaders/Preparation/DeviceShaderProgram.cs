using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

internal sealed record DeviceShaderProgram(PreviewGraphicsPipelineDesc Pipeline, List<DeviceShaderSource> Stages)
{
    internal static string SourceDigests(IReadOnlyList<DeviceShaderSource> stages) =>
        string.Join("+", stages.Select(static stage => ShaderContentDigest.ComputeUtf8(stage.Generated.Text).ToString()));

    internal static DeviceShaderProgram Prepare(PreviewGraphicsPipelineDesc desc, IShaderArtifactShareHub hub,
        ShaderTarget target, PreviewDeviceCapabilities caps)
    {
        if ((desc.Hull == null) != (desc.Domain == null))
            throw new NotSupportedException("A tessellation pipeline requires both hull and domain stages.");
        if (desc.IsBokehCollect)
            throw new NotSupportedException("The generated pipeline does not implement the append counter.");
        var inspector = new ShaderInspectionService(hub);
        List<DeviceShaderSource> stages = [];
        void Add(ShaderPreviewStage? stage, PreviewNativeShaderStage? native, ShaderPreviewProgramKind kind)
        {
            if (stage == null)
            {
                if (native != null)
                    throw new InvalidDataException($"No preview metadata for {kind}.");
                return;
            }
            var source = inspector.PrepareDeviceShader(stage, kind, target, desc.SpecializationConstants, native);
            if (source.Format == ShaderIrFormat.SpirV)
            {
                foreach (var resource in source.Query.Interface.Resources)
                {
                    if (resource.Kind == ResourceKind.Combined && resource.Usage != ShaderUsage.Declared &&
                        resource.Binding is { } binding && resource.Set is { } set && binding <= ushort.MaxValue && set <= short.MaxValue)
                    {
                        int slot = (int)((set << 16) | binding);
                        if (stage.Textures.Any(t => t.SamplerSlot == slot) && !stage.Textures.Any(t => t.Slot == slot))
                            throw new InvalidDataException($"Combined image and sampler disagree at set {set}, binding {binding}.");
                    }
                }
                PreviewSpirv.ValidateBindings(stage, source.Query.Interface);
            }
            if (stages.Count > 0)
                PreviewSpirv.Link(stages[^1].Query.Interface, source.Query.Interface);
            stages.Add(source);
        }
        Add(desc.Vertex, desc.NativeVertex, ShaderPreviewProgramKind.Vertex);
        Add(desc.Hull, desc.NativeHull, ShaderPreviewProgramKind.Hull);
        Add(desc.Domain, desc.NativeDomain, ShaderPreviewProgramKind.Domain);
        Add(desc.Geometry, desc.NativeGeometry, ShaderPreviewProgramKind.Geometry);
        Add(desc.Fragment, desc.NativeFragment, ShaderPreviewProgramKind.Pixel);
        if (desc.Fragment != null)
        {
            var colors = PreviewSpirv.Attachments(stages[^1].Query.Interface);
            colors.Validate(Math.Min(caps.MaxColorAttachments, desc.EffectiveColorTargetCount));
            desc = desc with { ColorTargetBlends = PreviewSpirv.MaskUnusedColors(desc, colors) };
        }
        return new(desc with { VertexAttributes = stages[0].VertexInputs(desc, hub) }, stages);
    }

    internal static DeviceShaderSource Compute(PreviewComputePipelineDesc desc, IShaderArtifactShareHub hub, ShaderTarget target)
    {
        var kernel = desc.Kernel;
        var source = new ShaderInspectionService(hub).PrepareDeviceShader(kernel.Stage, ShaderPreviewProgramKind.Compute,
            target, desc.SpecializationConstants, desc.NativeCompute);
        var group = source.Query.Interface.WorkgroupSize;
        if (group.Length != 3 || group.Any(static n => n == 0))
            throw new InvalidDataException($"Invalid workgroup size for {kernel.Name}.");
        if (kernel.ThreadsX != group[0] || kernel.ThreadsY != group[1] || kernel.ThreadsZ != group[2])
            throw new InvalidDataException($"The selected {kernel.Name} entry needs {group[0]} × {group[1]} × {group[2]} threads.");
        return source;
    }
}

internal readonly record struct DevicePipelineRoute(GraphicsRoute Route, ShaderPreviewBackendKind Backend,
    string Program, string Stage, string Origin, bool Direct, bool Legacy = false)
{
    internal string? SourceBytecodeDigest { get; init; }

    internal static DevicePipelineRoute Graphics(GraphicsRoute route, ShaderPreviewBackendKind backend,
        PreviewGraphicsPipelineDesc desc, bool legacy = false)
    {
        using var identity = ShaderDigestBuilder.Create();
        string stages = "", formats = "";
        string? bytecode = null;
        bool direct = true;
        void Add(ShaderPreviewStage? stage, PreviewNativeShaderStage? native, string kind)
        {
            if (stage == null && native == null) return;
            var (content, format, compatible) = Identify(stage!, native, backend);
            identity.AppendDigest(content);
            if (backend == ShaderPreviewBackendKind.Direct3D12)
                bytecode = bytecode == null ? content.ToString() : $"{bytecode}+{content}";
            identity.AppendUtf8(native?.EntryPoint ?? stage!.EntryPoint);
            AppendSpecializations(identity, native?.SpecializationConstants);
            stages += (stages.Length > 0 ? "+" : "") + kind;
            formats += (formats.Length > 0 ? "+" : "") + format;
            direct &= compatible;
        }
        Add(desc.Vertex, desc.NativeVertex, "VS");
        Add(desc.Hull, desc.NativeHull, "HS");
        Add(desc.Domain, desc.NativeDomain, "DS");
        Add(desc.Geometry, desc.NativeGeometry, "GS");
        Add(desc.Fragment, desc.NativeFragment, "PS");
        AppendSpecializations(identity, desc.SpecializationConstants);
        return new(route, backend, identity.Finish().ToString(), stages, formats, direct, legacy)
            { SourceBytecodeDigest = bytecode };
    }

    internal static DevicePipelineRoute Compute(GraphicsRoute route, ShaderPreviewBackendKind backend,
        PreviewComputePipelineDesc desc, bool legacy = false)
    {
        var (digest, format, direct) = Identify(desc.Kernel.Stage, desc.NativeCompute, backend);
        using var identity = ShaderDigestBuilder.Create();
        identity.AppendDigest(digest);
        identity.AppendUtf8(desc.NativeCompute?.EntryPoint ?? desc.Kernel.Stage.EntryPoint);
        AppendSpecializations(identity, desc.NativeCompute?.SpecializationConstants);
        AppendSpecializations(identity, desc.SpecializationConstants);
        return new(route, backend, identity.Finish().ToString(), "CS " + desc.Kernel.Name, format, direct, legacy)
            { SourceBytecodeDigest = backend == ShaderPreviewBackendKind.Direct3D12 ? digest.ToString() : null };
    }

    private static void AppendSpecializations(ShaderDigestBuilder key, IReadOnlyList<PreviewSpecializationConstantOverride>? values)
    {
        key.AppendInt32(values?.Count ?? 0);
        if (values is not { Count: > 0 }) return;
        foreach (var value in values.OrderBy(static v => v.ConstantId))
        {
            key.AppendUInt32(value.ConstantId);
            key.AppendUInt64(value.RawBits);
        }
    }

    private static (ShaderContentDigest, string, bool) Identify(ShaderPreviewStage stage,
        PreviewNativeShaderStage? native, ShaderPreviewBackendKind backend)
    {
        var bytes = native?.Bytecode ?? stage.Bytecode;
        string format = (backend == ShaderPreviewBackendKind.Direct3D12 ? null : native?.IrFormat.ToString())
            ?? (PreviewSpirv.IsModule(bytes) ? nameof(ShaderIrFormat.SpirV)
            : MultiIrShaderExtractor.DetectDxContainerFormat(bytes).ToString());
        return (ShaderContentDigest.Compute(bytes), format, format == nameof(ShaderIrFormat.Dxbc) ||
            backend == ShaderPreviewBackendKind.Direct3D12 && format == nameof(ShaderIrFormat.Dxil) ||
            backend == ShaderPreviewBackendKind.OpenGL && native?.IrFormat == PreviewShaderIrFormat.GlslCore);
    }

    internal T Create<T>(Func<T> generated, Func<T> original, Func<string?>? sourceDigests = null,
        bool supportsProfile = true, Func<string?>? pipelineDigests = null)
    {
        var captured = Route.LegacySource == Legacy ? Route : Route with { LegacySource = Legacy };
        bool verified = Stage.StartsWith("CS ", StringComparison.Ordinal) && Program == captured.VerifiedComputeProgram;
        var decision = captured.Decide(Origin.Contains(nameof(ShaderIrFormat.SpirV), StringComparison.Ordinal),
            pinned: Backend, supportsProfile: supportsProfile, validatedTranslation: verified);
        string independent = Backend switch
        {
            ShaderPreviewBackendKind.OpenGL => "GLSL 450",
            ShaderPreviewBackendKind.Direct3D12 => "HLSL SM6.0 → DXC → DXIL",
            _ => "HLSL SM5 → DXBC"
        };
        string previous = Backend == ShaderPreviewBackendKind.OpenGL
            ? Origin.Contains(nameof(ShaderIrFormat.Dxbc), StringComparison.Ordinal) ? "DXBC → OpenGL" : "GLSL"
            : Backend == ShaderPreviewBackendKind.Direct3D12 ? Origin : "DXBC";
        string? reason = verified && decision.Translate ? "Readback verified against the same native Vulkan dispatch." : decision.Reason;
        if (decision.Rejected)
        {
            Route.Report(Backend, Program, Stage, Origin, independent, false, reason, rejected: true,
                sourceBytecodeDigest: SourceBytecodeDigest);
            throw new NotSupportedException(reason);
        }
        if (decision.Translate)
        {
            try
            {
                var result = generated();
                Route.Report(Backend, Program, Stage, Origin, independent, true, reason, compiledSourceDigest: sourceDigests?.Invoke(),
                    sourceBytecodeDigest: SourceBytecodeDigest, pipelineBytecodeDigest: pipelineDigests?.Invoke());
                return result;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                reason = ex.Message;
                if (Route.Policy != ShaderTranslationPolicy.Prefer || !Direct)
                {
                    Route.Report(Backend, Program, Stage, Origin, independent, false, reason, rejected: true,
                        sourceBytecodeDigest: SourceBytecodeDigest);
                    throw;
                }
            }
        }
        try
        {
            var result = original();
            Route.Report(Backend, Program, Stage, Origin, previous, false, reason,
                sourceBytecodeDigest: SourceBytecodeDigest, pipelineBytecodeDigest: SourceBytecodeDigest);
            return result;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            Route.Report(Backend, Program, Stage, Origin, previous, false,
                reason == null ? ex.Message : $"{reason} / {ex.Message}", rejected: true, sourceBytecodeDigest: SourceBytecodeDigest);
            throw;
        }
    }
}
