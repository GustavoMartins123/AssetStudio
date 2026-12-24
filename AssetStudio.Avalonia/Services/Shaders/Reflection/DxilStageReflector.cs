using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Shaders.Reflection;

/// <summary>
/// IR format detection, DXIL reflection, and D3D12/DXIL graphics/compute stage assembly.
/// </summary>
internal static class DxilStageReflector
{
    internal static PreviewShaderIrFormat DetectStageIrFormat(ReadOnlySpan<byte> bytecode) =>
        VulkanShaderTranslator.Detect(bytecode);

    internal static bool IsDxilBytecode(ReadOnlySpan<byte> bytecode) =>
        MultiIrShaderExtractor.DetectDxContainerFormat(bytecode) == ShaderIrFormat.Dxil
        && DxilContainerParser.TryPeekProgramHeader(bytecode, out _);

    internal static DxilReflectionInfo ReflectDxilStage(ReadOnlySpan<byte> dxilBytecode) =>
        VulkanShaderArtifactCache.GetOrParseDxil(
            ShaderArtifactShareHub.Default,
            dxilBytecode,
            allowNonRasterStages: false).Reflection;

    internal static ShaderPreviewStage BuildDxilPreviewStage(byte[] dxilBytecode)
    {
        ArgumentNullException.ThrowIfNull(dxilBytecode);
        var reflection = VulkanShaderArtifactCache.GetOrParseDxil(
            ShaderArtifactShareHub.Default,
            dxilBytecode,
            allowNonRasterStages: false,
            ShaderContentDigest.Compute(dxilBytecode)).Reflection;
        return reflection.ToShaderPreviewStage(dxilBytecode, "main");
    }

    internal static LegacyShaderPreviewPass PrepareDxilGraphicsPass(
        string passName,
        byte[] vertexDxil,
        byte[] fragmentDxil,
        ShaderPreviewState? state = null,
        string lightMode = "Always",
        IReadOnlyList<string>? keywords = null)
    {
        ArgumentNullException.ThrowIfNull(vertexDxil);
        ArgumentNullException.ThrowIfNull(fragmentDxil);
        var vsProgram = VulkanShaderArtifactCache.GetOrParseDxil(
            ShaderArtifactShareHub.Default,
            vertexDxil,
            allowNonRasterStages: false,
            ShaderContentDigest.Compute(vertexDxil)).Program;
        if (vsProgram.Reflection.Stage != DxbcShaderStage.Vertex)
        {
            throw new InvalidDataException($"Expected DXIL Vertex stage for pass '{passName}', got {vsProgram.Reflection.Stage}.");
        }
        var psProgram = VulkanShaderArtifactCache.GetOrParseDxil(
            ShaderArtifactShareHub.Default,
            fragmentDxil,
            allowNonRasterStages: false,
            ShaderContentDigest.Compute(fragmentDxil)).Program;
        if (psProgram.Reflection.Stage != DxbcShaderStage.Pixel)
        {
            throw new InvalidDataException($"Expected DXIL Pixel stage for pass '{passName}', got {psProgram.Reflection.Stage}.");
        }
        return new LegacyShaderPreviewPass(
            passName ?? string.Empty,
            passName ?? string.Empty,
            lightMode ?? "Always",
            keywords ?? [],
            state ?? new ShaderPreviewState(),
            vsProgram.Reflection.ToShaderPreviewStage(vertexDxil, "main"),
            psProgram.Reflection.ToShaderPreviewStage(fragmentDxil, "main"));
    }

    internal static ShaderPreviewComputeKernel PrepareDxilComputeKernel(string shaderName, string kernelName, byte[] computeDxil)
    {
        ArgumentNullException.ThrowIfNull(computeDxil);
        var csProgram = VulkanShaderArtifactCache.GetOrParseDxil(
            ShaderArtifactShareHub.Default,
            computeDxil,
            allowNonRasterStages: false,
            ShaderContentDigest.Compute(computeDxil)).Program;
        if (csProgram.Reflection.Stage != DxbcShaderStage.Compute)
        {
            throw new InvalidDataException($"Expected DXIL Compute stage for kernel '{shaderName}/{kernelName}', got {csProgram.Reflection.Stage}.");
        }
        var refl = csProgram.Reflection;
        var outputs = new ShaderPreviewComputeOutput[refl.UnorderedAccessViews.Count];
        for (int i = 0; i < refl.UnorderedAccessViews.Count; i++)
        {
            var uav = refl.UnorderedAccessViews[i];
            ShaderPreviewTextureDimension? dim = DxilReflectionInfo.TryMapTextureDimension(uav.Kind, out var texDim, out _)
                ? texDim
                : null;
            outputs[i] = new ShaderPreviewComputeOutput(
                string.IsNullOrEmpty(uav.Name) ? $"u{uav.LowerBound}" : uav.Name,
                checked((int)uav.LowerBound),
                dim);
        }
        return new ShaderPreviewComputeKernel(
            shaderName ?? string.Empty,
            string.IsNullOrWhiteSpace(kernelName) ? refl.EntryPoint : kernelName,
            refl.ToShaderPreviewStage(computeDxil, "main"),
            Math.Max(1u, refl.ThreadsX),
            Math.Max(1u, refl.ThreadsY),
            Math.Max(1u, refl.ThreadsZ),
            outputs);
    }

    internal static ShaderPreviewStage BuildMergedD3d12Stage(ExtractedShaderStageIr extracted, ShaderPreviewProgramKind expectedStage)
    {
        if (extracted.Format == ShaderIrFormat.Dxil)
        {
            var program = VulkanShaderArtifactCache.GetOrParseDxil(
                ShaderArtifactShareHub.Default,
                extracted.Payload,
                allowNonRasterStages: false,
                ShaderContentDigest.Compute(extracted.Payload)).Program;
            if (program.Reflection.Stage != (DxbcShaderStage)expectedStage)
            {
                throw new InvalidDataException($"D3D12 DXIL stage ({program.Reflection.Stage}) does not match expected {expectedStage}.");
            }
            var reflected = program.Reflection.ToShaderPreviewStage(extracted.Payload, "main");
            return new ShaderPreviewStage(
                extracted.Payload,
                extracted.Buffers.Length > 0 ? extracted.Buffers : reflected.Buffers,
                extracted.Textures.Length > 0 ? extracted.Textures : reflected.Textures)
            {
                StructuredBuffers = extracted.StructuredBuffers.Length > 0 ? extracted.StructuredBuffers : reflected.StructuredBuffers,
                InlineSamplers = extracted.InlineSamplers.Length > 0 ? extracted.InlineSamplers : reflected.InlineSamplers,
                Uavs = extracted.Uavs.Length > 0 ? extracted.Uavs : reflected.Uavs,
                SpecializationConstants = extracted.SpecializationConstants,
                VertexChannels = extracted.VertexChannels,
                EntryPoint = "main"
            };
        }

        if (extracted.Format == ShaderIrFormat.Dxbc)
        {
            return new ShaderPreviewStage(extracted.Payload, extracted.Buffers, extracted.Textures)
            {
                StructuredBuffers = extracted.StructuredBuffers,
                InlineSamplers = extracted.InlineSamplers,
                Uavs = extracted.Uavs,
                SpecializationConstants = extracted.SpecializationConstants,
                VertexChannels = extracted.VertexChannels,
                EntryPoint = "main"
            };
        }

        throw new NotSupportedException($"Unsupported D3D12 shader IR format '{extracted.Format}'.");
    }
}
