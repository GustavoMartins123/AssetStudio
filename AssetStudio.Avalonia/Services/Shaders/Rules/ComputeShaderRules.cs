using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Shaders.Reflection;

namespace AssetStudio.Avalonia.Services.Shaders.Rules;

/// <summary>
/// Compute shader rules: dispatch UAV/buffer read-write hazard validation, structured-buffer
/// input verification, and DXIL compute kernel preparation.
/// </summary>
internal static class ComputeShaderRules
{
    internal static ShaderPreviewComputeKernel PrepareDxilComputeKernel(
        string shaderName,
        string kernelName,
        byte[] computeDxil) =>
        DxilStageReflector.PrepareDxilComputeKernel(shaderName, kernelName, computeDxil);

    internal static void ValidateStructuredBufferInputs(
        ShaderPreviewProgramOperation operation,
        IReadOnlySet<ShaderPreviewComputeBuffer> writtenBuffers)
    {
        foreach (var binding in operation.Stages.SelectMany(stage => stage.StructuredBuffers))
        {
            if (operation.ComputeBuffers?.TryGetValue(binding.Name, out var buffer) == true)
            {
                if (!writtenBuffers.Contains(buffer))
                {
                    throw new InvalidDataException($"Compute buffer '{binding.Name}' has no earlier writer in this preview.");
                }
            }
            else if (operation is ShaderPreviewDispatch)
            {
                throw new InvalidDataException($"No input buffer is bound for '{binding.Name}'.");
            }
        }
    }

    internal static bool ValidateDispatch(
        ShaderPreviewDispatch dispatch,
        Action<ShaderPreviewProgramOperation, ShaderPreviewRenderTarget?> prepareInputs,
        HashSet<ShaderPreviewRenderTarget> renderedTargets,
        HashSet<ShaderPreviewComputeBuffer> writtenBuffers,
        int maxRenderSize)
    {
        try
        {
            prepareInputs(dispatch, null);
            foreach (var binding in dispatch.Kernel.Outputs)
            {
                if (binding.Dimension is ShaderPreviewTextureDimension.Texture2D
                    or ShaderPreviewTextureDimension.Texture2DArray)
                {
                    var target = dispatch.TextureOutputs?.GetValueOrDefault(binding.Name);
                    bool withinBounds = maxRenderSize <= 0
                        || (target != null && target.Size <= maxRenderSize && target.Height <= maxRenderSize);
                    if (target is not { UnorderedAccess: true } || target.MipLevels < 1 || target.Size <= 0 ||
                        target.Height <= 0 || !withinBounds ||
                        target.Dimension != binding.Dimension || target.ArraySize <= 0 ||
                        dispatch.Inputs?.Values.Contains(target) == true)
                    {
                        throw new InvalidDataException($"Invalid writable texture for '{binding.Name}'.");
                    }
                    renderedTargets.Add(target);
                    continue;
                }
                if (binding.Dimension.HasValue)
                {
                    throw new NotSupportedException($"Compute output '{binding.Name}' requires an unsupported texture dimension '{binding.Dimension.Value}'.");
                }
                var buffer = dispatch.ComputeBuffers?.GetValueOrDefault(binding.Name)
                    ?? throw new InvalidDataException($"No writable buffer is bound for '{binding.Name}'.");
                if (dispatch.Kernel.Stage.StructuredBuffers.Any(input => dispatch.ComputeBuffers!.GetValueOrDefault(input.Name) == buffer))
                {
                    throw new InvalidDataException($"Compute buffer '{buffer.Name}' is bound for both read and write.");
                }
                writtenBuffers.Add(buffer);
            }
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException)
        {
            throw new NotSupportedException($"{dispatch.Kernel.ShaderName}/{dispatch.Kernel.Name}. {error.Message}", error);
        }
        return true;
    }
}
