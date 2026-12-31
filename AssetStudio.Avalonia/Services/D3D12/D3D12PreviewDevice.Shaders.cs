using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    public bool TranslatesSpirvGraphics => GraphicsRouting.Current.Decide(false, pinned: BackendKind,
        supportsProfile: ShaderModel >= 0x60).Translate;

    public bool TranslatesSpirvCompute
    {
        get
        {
            var route = GraphicsRouting.Current;
            return route.Decide(true, pinned: BackendKind, supportsProfile: ShaderModel >= 0x60,
                validatedTranslation: route.VerifiedComputeProgram != null).Translate;
        }
    }

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        var route = DevicePipelineRoute.Graphics(GraphicsRouting.Current, BackendKind, desc);
        var token = route.Route.Token;
        token.ThrowIfCancellationRequested();
        string? digest = null, pipelineDigest = null;
        return route.Create(Translate, () => CreateNativeGraphics(desc), () => digest,
            supportsProfile: ShaderModel >= 0x60 && IsSpirvOnly(route.Origin), pipelineDigests: () => pipelineDigest);

        GpuGraphicsPipelineHandle Translate()
        {
            var prepared = DeviceShaderProgram.Prepare(desc, ShaderArtifactShareHub.Default,
                ShaderTarget.Hlsl, Capabilities);
            var pipeline = prepared.Pipeline;
            List<string> digests = [];
            List<string> binaries = [];
            foreach (var stage in prepared.Stages)
            {
                token.ThrowIfCancellationRequested();
                var native = CompileStage(stage, token, out var sourceDigest);
                digests.Add(sourceDigest);
                binaries.Add(ShaderContentDigest.Compute(native.Bytecode).ToString());
                pipeline = stage.Kind switch
                {
                    ShaderPreviewProgramKind.Vertex => pipeline with { NativeVertex = native },
                    ShaderPreviewProgramKind.Pixel => pipeline with { NativeFragment = native },
                    ShaderPreviewProgramKind.Geometry => pipeline with { NativeGeometry = native },
                    ShaderPreviewProgramKind.Hull => pipeline with { NativeHull = native },
                    ShaderPreviewProgramKind.Domain => pipeline with { NativeDomain = native },
                    _ => throw new NotSupportedException($"Unexpected stage in graphics pipeline: {stage.Kind}.")
                };
            }
            digest = string.Join("+", digests);
            pipelineDigest = string.Join("+", binaries);
            var attributes = pipeline.VertexAttributes.Select(static attribute => attribute with
            {
                SemanticName = "TEXCOORD",
                SemanticIndex = attribute.Location ?? throw new InvalidDataException("Unresolved shader input location.")
            }).ToArray();
            token.ThrowIfCancellationRequested();
            return CreateNativeGraphics(pipeline with { VertexAttributes = attributes, SpecializationConstants = null });
        }
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        var route = DevicePipelineRoute.Compute(GraphicsRouting.Current, BackendKind, desc);
        var token = route.Route.Token;
        token.ThrowIfCancellationRequested();
        string? digest = null, pipelineDigest = null;
        return route.Create(Translate, () => CreateNativeCompute(desc), () => digest,
            supportsProfile: ShaderModel >= 0x60 && IsSpirvOnly(route.Origin), pipelineDigests: () => pipelineDigest);

        GpuComputePipelineHandle Translate()
        {
            var prepared = DeviceShaderProgram.Compute(desc, ShaderArtifactShareHub.Default, ShaderTarget.Hlsl);
            var native = CompileStage(prepared, token, out digest);
            pipelineDigest = ShaderContentDigest.Compute(native.Bytecode).ToString();
            token.ThrowIfCancellationRequested();
            return CreateNativeCompute(desc with { NativeCompute = native, SpecializationConstants = null });
        }
    }

    // Original Direct3D containers never pass through a SPIR-V converter.
    private static bool IsSpirvOnly(string origin)
    {
        foreach (var stage in origin.AsSpan().Split('+'))
            if (!origin.AsSpan()[stage].SequenceEqual(nameof(ShaderIrFormat.SpirV))) return false;
        return true;
    }

    private PreviewNativeShaderStage CompileStage(DeviceShaderSource source, CancellationToken token,
        out string digest)
    {
        var hlsl = D3D12ShaderCompiler.BindRegisters(source);
        var entry = source.Generated.EntryPoint;
        var code = D3D12ShaderCompiler.Compile(hlsl, entry, source.Kind, ShaderModel, token);
        digest = ShaderContentDigest.ComputeUtf8(hlsl).ToString();
        return new(PreviewShaderIrFormat.Dxil, code, entry);
    }
}
