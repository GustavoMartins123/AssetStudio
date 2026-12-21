using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Pre-pass analyzer scanning DXBC declarations and instructions for SPIR-V capabilities,
/// comparison textures/samplers, subroutine labels, and UAV append/consume counters.
/// </summary>
internal static class DxbcSpirVUsageAnalyzer
{
    internal static void Analyze(DxbcSpirVTranslationContext ctx)
    {
        var program = ctx.Program;

        foreach (var s in program.Samplers)
        {
            if (s.IsComparison) ctx.ComparisonSamplers.Add(s.Slot);
        }

        var uavIsBuffer = new HashSet<int>();
        foreach (var u in program.UnorderedAccessViews)
        {
            if (u.Dimension is DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.Buffer)
            {
                uavIsBuffer.Add(u.Slot);
            }
            if (u.HasCounter)
            {
                ctx.CounterUavSlots.Add(u.Slot);
            }
        }

        foreach (var inst in program.Instructions)
        {
            switch (inst.Opcode)
            {
                case DxbcOpcode.Label:
                    ctx.HasSubroutines = true;
                    break;
                case DxbcOpcode.SampleC:
                case DxbcOpcode.SampleCLz:
                case DxbcOpcode.Gather4C:
                case DxbcOpcode.Gather4PoC:
                    if (inst.Operands.Length >= 3 && inst.Operands[2].Type == DxbcOperandType.Resource && inst.Operands[2].Indices.Length > 0)
                    {
                        ctx.ComparisonTextures.Add((int)inst.Operands[2].Indices[0].Immediate);
                    }
                    break;
                case DxbcOpcode.ResInfo:
                case DxbcOpcode.SampleInfo:
                case DxbcOpcode.SamplePos:
                case DxbcOpcode.Lod:
                    ctx.AddCapability(SpirVCapability.ImageQuery);
                    break;
                case DxbcOpcode.DerivRtxFine:
                case DxbcOpcode.DerivRtxCoarse:
                case DxbcOpcode.DerivRtyFine:
                case DxbcOpcode.DerivRtyCoarse:
                    ctx.AddCapability(SpirVCapability.DerivativeControl);
                    break;
                case DxbcOpcode.EvalCentroid:
                case DxbcOpcode.EvalSampleIndex:
                case DxbcOpcode.EvalSnapped:
                    ctx.AddCapability(SpirVCapability.InterpolationFunction);
                    break;
                case DxbcOpcode.LdUavTyped:
                    if (inst.Operands.Length >= 3 && inst.Operands[2].Indices.Length > 0 && !uavIsBuffer.Contains((int)inst.Operands[2].Indices[0].Immediate))
                    {
                        ctx.AddCapability(SpirVCapability.StorageImageReadWithoutFormat);
                    }
                    break;
                case DxbcOpcode.StoreUavTyped:
                    if (inst.Operands.Length >= 1 && inst.Operands[0].Indices.Length > 0 && !uavIsBuffer.Contains((int)inst.Operands[0].Indices[0].Immediate))
                    {
                        ctx.AddCapability(SpirVCapability.StorageImageWriteWithoutFormat);
                    }
                    break;
                case DxbcOpcode.ImmAtomicAlloc:
                case DxbcOpcode.ImmAtomicConsume:
                    if (inst.Operands.Length >= 2 && inst.Operands[1].Indices.Length > 0)
                    {
                        ctx.CounterUavSlots.Add((int)inst.Operands[1].Indices[0].Immediate);
                    }
                    break;
            }
        }
    }
}
