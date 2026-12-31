using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        bool native = GraphicsRouting.Current.Backend == ShaderPreviewBackendKind.Direct3D12;
        var refl = ReflectProgram(computeDxil, native);
        if (refl.Stage != DxbcShaderStage.Compute)
        {
            throw new InvalidDataException($"Expected DXIL Compute stage for kernel '{shaderName}/{kernelName}', got {refl.Stage}.");
        }
        var stage = refl.ToShaderPreviewStage(computeDxil, "main");
        if (native) stage = MapSpaces(stage, refl);
        var outputs = new ShaderPreviewComputeOutput[refl.UnorderedAccessViews.Count];
        for (int i = 0; i < refl.UnorderedAccessViews.Count; i++)
        {
            var uav = refl.UnorderedAccessViews[i];
            ShaderPreviewTextureDimension? dim = DxilReflectionInfo.TryMapTextureDimension(uav.Kind, out var texDim, out _)
                ? texDim
                : null;
            outputs[i] = new ShaderPreviewComputeOutput(
                string.IsNullOrEmpty(uav.Name) ? $"u{uav.LowerBound}" : uav.Name,
                native ? Pack(uav.Space, uav.LowerBound) : checked((int)uav.LowerBound),
                dim);
        }
        var result = new ShaderPreviewComputeKernel(
            shaderName ?? string.Empty,
            string.IsNullOrWhiteSpace(kernelName) ? refl.EntryPoint : kernelName,
            stage,
            Math.Max(1u, refl.ThreadsX),
            Math.Max(1u, refl.ThreadsY),
            Math.Max(1u, refl.ThreadsZ),
            outputs);
        return native ? result with
        {
            Renderer = ComputeShaderRenderer.Direct3D12,
            Platform = ShaderCompilerPlatform.D3D12,
            IrFormat = ShaderIrFormat.Dxil
        } : result;
    }

    private static DxilReflectionInfo ReflectProgram(byte[] payload, bool native)
    {
        var hub = ShaderArtifactShareHub.Default;
        var digest = ShaderContentDigest.Compute(payload);
        return native
            ? hub.GetOrCreateCache<ShaderContentDigest, DxilReflectionInfo>("dx12.stage.reflection")
                .GetOrAdd(digest, _ => DxilProgramParser.Reflect(payload), _ => payload.LongLength)
            : VulkanShaderArtifactCache.GetOrParseDxil(hub, payload, allowNonRasterStages: false, digest).Reflection;
    }

    internal static ShaderPreviewStage BuildMergedD3d12Stage(ExtractedShaderStageIr extracted, ShaderPreviewProgramKind expectedStage,
        bool native = false)
    {
        var format = native ? MultiIrShaderExtractor.DetectDxContainerFormat(extracted.Payload) : extracted.Format;
        if (format == ShaderIrFormat.Dxil)
        {
            var reflection = ReflectProgram(extracted.Payload, native);
            if (reflection.Stage != (DxbcShaderStage)expectedStage)
            {
                throw new InvalidDataException($"D3D12 DXIL stage ({reflection.Stage}) does not match expected {expectedStage}.");
            }
            var reflected = reflection.ToShaderPreviewStage(extracted.Payload, "main");
            var merged = new ShaderPreviewStage(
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
            return native ? MapSpaces(merged, reflection) : merged;
        }

        if (format == ShaderIrFormat.Dxbc)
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

        throw new NotSupportedException($"Unsupported D3D12 shader IR format '{format}'.");
    }

    private static int Pack(uint space, uint register)
    {
        if (space > short.MaxValue || register > ushort.MaxValue)
            throw new NotSupportedException($"DXIL space {space}, register {register} cannot fit the preview binding.");
        return (int)(space << 16 | register);
    }

    internal static ShaderPreviewStage MapSpaces(ShaderPreviewStage stage, DxilReflectionInfo info)
    {
        if (!info.ConstantBuffers.Any(static x => x.Space != 0) &&
            !info.ShaderResourceViews.Any(static x => x.Space != 0) &&
            !info.UnorderedAccessViews.Any(static x => x.Space != 0) &&
            !info.Samplers.Any(static x => x.Space != 0)) return stage;

        static int Resolve(IReadOnlyList<DxilResourceDecl> declarations, string? name, int register, int? space)
        {
            if (register < 0) return register;
            DxilResourceDecl? chosen = null;
            DxilResourceDecl? named = null;
            bool ambiguous = false;
            bool duplicateName = false;
            int raw = register & ushort.MaxValue;
            if (register > ushort.MaxValue) space = register >> 16;
            foreach (var candidate in declarations)
            {
                if (candidate.LowerBound != (uint)raw) continue;
                // Stripped DXIL can give both declarations the same synthesized name.
                if (candidate.Space == space)
                    return Pack(candidate.Space, candidate.LowerBound);
                if (space > 0 && candidate.Space != space) continue;
                if (name != null && candidate.Name.Equals(name, StringComparison.Ordinal))
                {
                    duplicateName |= named != null;
                    named = candidate;
                }
                ambiguous |= chosen != null;
                chosen = candidate;
            }
            if (named != null && !duplicateName) return Pack(named.Space, named.LowerBound);
            if (ambiguous) throw new InvalidDataException($"Ambiguous DXIL binding {name} at register {register}.");
            if (chosen == null) throw new InvalidDataException($"Missing DXIL binding {name} at register {register}, space {space}.");
            return Pack(chosen.Space, chosen.LowerBound);
        }

        return stage with
        {
            Buffers = stage.Buffers.Select(x => x with
                { Slot = Resolve(info.ConstantBuffers, x.Name, x.Slot, x.DescriptorSet) }).ToArray(),
            Textures = stage.Textures.Select(x => x with
            {
                Slot = Resolve(info.ShaderResourceViews, x.Name, x.Slot, x.DescriptorSet),
                SamplerSlot = Resolve(info.Samplers, "sampler" + x.Name, x.SamplerSlot, null)
            }).ToArray(),
            StructuredBuffers = stage.StructuredBuffers.Select(x => x with
                { Slot = Resolve(info.ShaderResourceViews, x.Name, x.Slot, x.DescriptorSet) }).ToArray(),
            Uavs = stage.Uavs.Select(x => x with
                { Slot = Resolve(info.UnorderedAccessViews, x.Name, x.Slot, x.DescriptorSet) }).ToArray(),
            InlineSamplers = stage.InlineSamplers.Select((x, i) => x with
            {
                Slot = info.Samplers.Count == stage.InlineSamplers.Length && info.Samplers[i].LowerBound == x.Slot
                    ? Pack(info.Samplers[i].Space, info.Samplers[i].LowerBound)
                    : Resolve(info.Samplers, null, x.Slot, null)
            }).ToArray()
        };
    }
}
