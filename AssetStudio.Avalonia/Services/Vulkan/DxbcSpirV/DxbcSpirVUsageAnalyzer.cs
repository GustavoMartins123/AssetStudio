using System;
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

        if (program.Stage is DxbcShaderStage.Vertex or DxbcShaderStage.Domain &&
            ctx.Profile.MaxSpirVVersion >= SpirVConstants.Version15 &&
            ctx.Profile.SupportsShaderOutputLayer)
        {
            foreach (var elem in program.Outputs)
            {
                if (elem.SystemValue is DxbcSystemValue.RenderTargetArrayIndex or DxbcSystemValue.ViewportArrayIndex ||
                    elem.SemanticName.Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase) ||
                    elem.SemanticName.Equals("SV_ViewportArrayIndex", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.RequireSpirVVersion(SpirVConstants.Version15);
                    break;
                }
            }
        }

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

        var readImageUavSlots = new HashSet<int>();
        var writeImageUavSlots = new HashSet<int>();

        foreach (var inst in program.Instructions)
        {
            switch (inst.Opcode)
            {
                case DxbcOpcode.Label:
                    ctx.HasSubroutines = true;
                    break;
                case DxbcOpcode.Discard:
                    if (program.Stage == DxbcShaderStage.Pixel && ctx.Profile.UseDemoteToHelperInvocation)
                    {
                        if (ctx.Profile.MaxSpirVVersion >= SpirVConstants.Version16)
                        {
                            ctx.RequireSpirVVersion(SpirVConstants.Version16);
                        }
                        else
                        {
                            ctx.AddExtension(SpirVConstants.ExtDemoteToHelperInvocation);
                        }
                        ctx.AddCapability(SpirVCapability.DemoteToHelperInvocation);
                    }
                    break;
                case DxbcOpcode.SampleC:
                case DxbcOpcode.SampleCLz:
                case DxbcOpcode.Gather4C:
                    if (inst.Operands.Length >= 3 && inst.Operands[2].Type == DxbcOperandType.Resource && inst.Operands[2].Indices.Length > 0)
                    {
                        ctx.ComparisonTextures.Add((int)inst.Operands[2].Indices[0].Immediate);
                    }
                    break;
                case DxbcOpcode.Gather4Po:
                    if (!ctx.Profile.SupportsImageGatherExtended)
                    {
                        throw SpirVTranslationDiagnostics.CapabilityRequired(
                            ctx.StageName,
                            "shaderImageGatherExtended",
                            "Vulkan device does not support shaderImageGatherExtended required by gather4_po.");
                    }
                    ctx.AddCapability(SpirVCapability.ImageGatherExtended);
                    break;
                case DxbcOpcode.Gather4PoC:
                    if (inst.Operands.Length >= 4 && inst.Operands[3].Type == DxbcOperandType.Resource && inst.Operands[3].Indices.Length > 0)
                    {
                        ctx.ComparisonTextures.Add((int)inst.Operands[3].Indices[0].Immediate);
                    }
                    if (!ctx.Profile.SupportsImageGatherExtended)
                    {
                        throw SpirVTranslationDiagnostics.CapabilityRequired(
                            ctx.StageName,
                            "shaderImageGatherExtended",
                            "Vulkan device does not support shaderImageGatherExtended required by gather4_po_c.");
                    }
                    ctx.AddCapability(SpirVCapability.ImageGatherExtended);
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
                    if (inst.Opcode is DxbcOpcode.EvalSampleIndex or DxbcOpcode.EvalSnapped && !ctx.Profile.SupportsSampleRateShading)
                    {
                        throw SpirVTranslationDiagnostics.CapabilityRequired(
                            ctx.StageName,
                            "sampleRateShading",
                            $"Vulkan device does not support sampleRateShading required by {inst.Opcode}.");
                    }
                    ctx.AddCapability(SpirVCapability.InterpolationFunction);
                    break;
                case DxbcOpcode.LdUavTyped:
                    if (inst.Operands.Length >= 3 && inst.Operands[2].Indices.Length > 0)
                    {
                        int slot = (int)inst.Operands[2].Indices[0].Immediate;
                        if (!uavIsBuffer.Contains(slot))
                        {
                            readImageUavSlots.Add(slot);
                        }
                    }
                    break;
                case DxbcOpcode.StoreUavTyped:
                    if (inst.Operands.Length >= 1 && inst.Operands[0].Indices.Length > 0)
                    {
                        int slot = (int)inst.Operands[0].Indices[0].Immediate;
                        if (!uavIsBuffer.Contains(slot))
                        {
                            writeImageUavSlots.Add(slot);
                        }
                    }
                    break;
                case DxbcOpcode.AtomicIAdd:
                case DxbcOpcode.AtomicAnd:
                case DxbcOpcode.AtomicOr:
                case DxbcOpcode.AtomicXor:
                case DxbcOpcode.AtomicIMin:
                case DxbcOpcode.AtomicIMax:
                case DxbcOpcode.AtomicUMin:
                case DxbcOpcode.AtomicUMax:
                case DxbcOpcode.AtomicCmpStore:
                    if (inst.Operands.Length >= 1 && inst.Operands[0].Type == DxbcOperandType.UnorderedAccessView && inst.Operands[0].Indices.Length > 0)
                    {
                        ctx.AtomicUavSlots.Add((int)inst.Operands[0].Indices[0].Immediate);
                    }
                    break;
                case DxbcOpcode.ImmAtomicIAdd:
                case DxbcOpcode.ImmAtomicAnd:
                case DxbcOpcode.ImmAtomicOr:
                case DxbcOpcode.ImmAtomicXor:
                case DxbcOpcode.ImmAtomicExch:
                case DxbcOpcode.ImmAtomicCmpExch:
                case DxbcOpcode.ImmAtomicIMin:
                case DxbcOpcode.ImmAtomicIMax:
                case DxbcOpcode.ImmAtomicUMin:
                case DxbcOpcode.ImmAtomicUMax:
                    if (inst.Operands.Length >= 2 && inst.Operands[1].Type == DxbcOperandType.UnorderedAccessView && inst.Operands[1].Indices.Length > 0)
                    {
                        ctx.AtomicUavSlots.Add((int)inst.Operands[1].Indices[0].Immediate);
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

        foreach (int slot in readImageUavSlots)
        {
            if (!ctx.AtomicUavSlots.Contains(slot))
            {
                if (ctx.Profile.SupportsStorageImageReadWithoutFormat)
                {
                    ctx.AddCapability(SpirVCapability.StorageImageReadWithoutFormat);
                }
                else
                {
                    ctx.ExplicitFormatImageUavSlots.Add(slot);
                }
            }
        }
        foreach (int slot in writeImageUavSlots)
        {
            if (!ctx.AtomicUavSlots.Contains(slot))
            {
                if (ctx.Profile.SupportsStorageImageWriteWithoutFormat)
                {
                    ctx.AddCapability(SpirVCapability.StorageImageWriteWithoutFormat);
                }
                else
                {
                    ctx.ExplicitFormatImageUavSlots.Add(slot);
                }
            }
        }
    }
}
