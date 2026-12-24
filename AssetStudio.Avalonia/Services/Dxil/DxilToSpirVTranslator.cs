using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Deterministic, pure-C#, off-frame DXIL (Shader Model 6.x) to Vulkan SPIR-V 1.0+ translator.
/// Orchestrates modular resource planning, stage I/O, structured CFG emission, LLVM/DXIL intrinsic
/// lowering, and structural SPIR-V binary validation via <see cref="SpirVBinaryValidator"/>.
/// </summary>
internal sealed class DxilToSpirVTranslator
{
    internal const string TranslatorVersion = "dxil-spirv-v1";

    internal readonly record struct SpirVModuleSummary(
        uint Version,
        uint Bound,
        int InstructionCount,
        IReadOnlyList<uint> Capabilities)
    {
        internal IReadOnlyList<string> Extensions { get; init; } = Array.Empty<string>();
        internal IReadOnlyList<uint> ExecutionModels { get; init; } = Array.Empty<uint>();
        internal IReadOnlyList<uint> ExecutionModes { get; init; } = Array.Empty<uint>();
        internal int FunctionCount { get; init; }
        internal int BasicBlockCount { get; init; }
    }

    internal static SpirVModuleSummary ValidateSpirVWords(byte[] spirvBytes)
    {
        ArgumentNullException.ThrowIfNull(spirvBytes);
        return ValidateSpirVWords(spirvBytes.AsSpan());
    }

    internal static SpirVModuleSummary ValidateSpirVWords(ReadOnlySpan<byte> spirvBytes)
    {
        if (!TryValidateSpirVWords(spirvBytes, out string? error, out var summary))
        {
            throw new InvalidDataException(error);
        }
        return summary;
    }

    internal static bool TryValidateSpirVWords(ReadOnlySpan<byte> spirvBytes, out string? error, out SpirVModuleSummary summary)
    {
        if (!SpirVBinaryValidator.TryValidate(spirvBytes, out error, out var result))
        {
            summary = default;
            return false;
        }
        summary = new SpirVModuleSummary(result.Version, result.Bound, result.InstructionCount, result.Capabilities)
        {
            Extensions = result.Extensions,
            ExecutionModels = result.ExecutionModels,
            ExecutionModes = result.ExecutionModes,
            FunctionCount = result.FunctionCount,
            BasicBlockCount = result.BasicBlockCount
        };
        return true;
    }

    internal static byte[] Translate(DxilProgram program, VulkanShaderTargetProfile targetProfile) =>
        Translate(program, targetProfile, DefaultOptionsForProfile(targetProfile));

    internal static byte[] Translate(ReadOnlySpan<byte> dxilContainerBytes, VulkanShaderTargetProfile targetProfile) =>
        Translate(DxilProgramParser.Parse(dxilContainerBytes), targetProfile);

    internal static byte[] Translate(DxilProgram program, VulkanShaderTargetProfile targetProfile, DxilSpirVTranslationOptions options)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Reflection.ShaderKind is not (DxilShaderKind.Vertex or DxilShaderKind.Pixel or DxilShaderKind.Compute))
        {
            throw SpirVTranslationDiagnostics.UnsupportedStage(
                "DXIL",
                program.Reflection.ShaderKind.ToString(),
                $"Built-in DXIL-to-SPIR-V translator currently supports Vertex, Pixel, and Compute shaders (got {program.Reflection.ShaderKind} SM {program.Reflection.ShaderModelMajor}.{program.Reflection.ShaderModelMinor}).");
        }
        return BuildSpirVModule(program, targetProfile, options);
    }

    internal static byte[] Translate(ReadOnlySpan<byte> dxilContainerBytes, VulkanShaderTargetProfile targetProfile, DxilSpirVTranslationOptions options)
    {
        var program = DxilProgramParser.Parse(dxilContainerBytes);
        return Translate(program, targetProfile, options);
    }

    internal static DxilSpirVTranslationOptions DefaultOptionsForProfile(VulkanShaderTargetProfile profile) =>
        new(
            EnableDynamicDescriptorIndexing: profile.SupportsBindlessTextures,
            EnableTypedBuffers: profile.SupportsBindlessTextures || profile.MaxSpirVVersion >= SpirVConstants.Version15);

    private static byte[] BuildSpirVModule(
        DxilProgram program,
        VulkanShaderTargetProfile targetProfile,
        DxilSpirVTranslationOptions options)
    {
        var ctx = new DxilTranslationContext(program, targetProfile, options);
        var types = new DxilTypeResolver(ctx);
        var resources = new DxilResourceBindingPlanner(ctx, types);
        var stageIo = new DxilStageIoEmitter(ctx, types);
        var textureOps = new DxilTextureOperations(ctx, types, resources);
        var bufferOps = new DxilBufferAndMemoryOperations(ctx, types, resources);
        var computeOps = new DxilComputeAndWaveOperations(ctx, types, resources, bufferOps);
        var instructionLowering = new DxilInstructionLowering(ctx, bufferOps, computeOps);
        var intrinsicDispatcher = new DxilIntrinsicDispatcher(ctx, stageIo, instructionLowering, textureOps, bufferOps, computeOps);
        var cfgAnalyzer = new DxilControlFlowAnalyzer(ctx);
        var cfgEmitter = new DxilControlFlowEmitter(ctx, types, stageIo, cfgAnalyzer, instructionLowering, intrinsicDispatcher);

        ctx.InitModuleHeaderAndCoreTypes();
        resources.PreScanHandlesAndCapabilities();
        stageIo.DeclareStageIo();
        resources.DeclareResources();
        computeOps.DeclareWorkgroupGlobals();

        uint tFn = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.TypeFunction, tFn, ctx.TVoid);
        uint mainFn = ctx.AllocId();

        cfgEmitter.EmitFunctionBody();

        uint execModel = ctx.Reflection.Stage switch
        {
            DxbcShaderStage.Vertex => SpirVExecutionModel.Vertex,
            DxbcShaderStage.Pixel => SpirVExecutionModel.Fragment,
            DxbcShaderStage.Compute => SpirVExecutionModel.GLCompute,
            _ => throw SpirVTranslationDiagnostics.UnsupportedStage("DXIL", ctx.StageName)
        };

        var entryPointInterfaces = BuildEntryPointInterfaces(ctx);
        ctx.Builder.EmitEntryPoint(execModel, mainFn, "main", entryPointInterfaces);
        stageIo.EmitExecutionModes(mainFn);

        return ctx.Builder.BuildBytes(ctx.TVoid, mainFn, tFn);
    }

    private static List<uint> BuildEntryPointInterfaces(DxilTranslationContext ctx)
    {
        var interfaces = new List<uint>(ctx.InterfaceVars.Count);
        var seen = new HashSet<uint>();
        foreach (uint varId in ctx.InterfaceVars)
        {
            if (seen.Add(varId))
            {
                interfaces.Add(varId);
            }
        }

        if (ctx.Builder.Version < SpirVConstants.Version14)
        {
            return interfaces;
        }

        var types = ctx.Types;
        int cursor = 0;
        while (cursor < types.Count)
        {
            uint hdr = types[cursor];
            int wordCount = (int)(hdr >> 16);
            if (wordCount <= 0 || cursor + wordCount > types.Count)
            {
                break;
            }
            uint opcode = hdr & 0xFFFFu;
            if (opcode == SpirVOp.Variable && wordCount >= 4)
            {
                uint varId = types[cursor + 2];
                uint storageClass = types[cursor + 3];
                if (storageClass != SpirVStorageClass.Function && seen.Add(varId))
                {
                    interfaces.Add(varId);
                }
            }
            cursor += wordCount;
        }

        return interfaces;
    }
}
