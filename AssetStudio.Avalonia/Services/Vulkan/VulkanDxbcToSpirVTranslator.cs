using System;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Self-contained, deterministic SM4/SM5 DXBC to Vulkan SPIR-V 1.0/1.5 translator facade.
/// Delegates translation to modular emitters in <see cref="DxbcSpirV"/>, shared binding computation
/// to <see cref="SpirVDescriptorBindings"/>, and built-in compaction compute kernels to
/// <see cref="VulkanBuiltinSpirVKernels"/>.
/// Fails explicitly on any unsupported stage, opcode, operand, or resource declaration.
/// </summary>
internal sealed class VulkanDxbcToSpirVTranslator
{
    internal const int FallbackMdiDrawDataSlot = 10;
    internal const uint FallbackMdiDrawDataStrideUInts = 68u;
    internal const uint FallbackMdiDrawIndexLocation = 8u;

    internal static int ComputeDxbcBinding(DxbcShaderStage stage, int bank, int slot) =>
        SpirVDescriptorBindings.ComputeD3DRegisterBinding((int)stage, bank, slot);

    internal static byte[] Translate(DxbcProgram program, VulkanShaderTargetProfile targetProfile)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Stage is not (DxbcShaderStage.Vertex or DxbcShaderStage.Pixel or DxbcShaderStage.Compute
            or DxbcShaderStage.Geometry or DxbcShaderStage.Hull or DxbcShaderStage.Domain))
        {
            throw SpirVTranslationDiagnostics.UnsupportedStage("DXBC", program.Stage.ToString());
        }
        return DxbcSpirVInstructionDispatcher.Translate(program, targetProfile);
    }

    internal static byte[] TranslateFallbackPbrMdi(DxbcProgram program, VulkanShaderTargetProfile targetProfile, bool bindless)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Stage is not (DxbcShaderStage.Vertex or DxbcShaderStage.Pixel))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                program.Stage.ToString(),
                "Fallback PBR MDI",
                $"Fallback PBR MDI specialization only supports Vertex and Pixel stages (got {program.Stage}).");
        }
        if (bindless && !targetProfile.SupportsBindlessTextures)
        {
            throw SpirVTranslationDiagnostics.CapabilityRequired(
                program.Stage.ToString(),
                "BindlessTextures",
                "Bindless Fallback PBR specialization requires enabled sampled image descriptor indexing.");
        }
        return DxbcSpirVInstructionDispatcher.Translate(program, targetProfile, new DxbcSpirVFallbackMdiStrategy(bindless));
    }

    internal static byte[] BuildCompactVisibleIndirectDrawsSpirV() =>
        VulkanBuiltinSpirVKernels.BuildCompactVisibleIndirectDrawsSpirV();
}
