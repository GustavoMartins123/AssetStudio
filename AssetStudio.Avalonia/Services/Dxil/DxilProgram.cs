using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Dxil;

internal sealed record DxilProgram(
    DxilContainer Container,
    LlvmModule Module,
    LlvmFunction EntryFunction,
    DxilReflectionInfo Reflection);

/// <summary>
/// Parses a DXIL container + LLVM 3.7 bitcode module and extracts complete shader reflection
/// (stage, shader model, entry point, threadgroup size, signatures, CBuffers with field layouts,
/// SRVs, UAVs, samplers) purely in C# without external dependencies.
/// </summary>
internal static class DxilProgramParser
{
    internal static DxilProgram Parse(byte[] dxilContainerBytes)
    {
        ArgumentNullException.ThrowIfNull(dxilContainerBytes);
        return Parse(dxilContainerBytes.AsSpan());
    }

    internal static DxilProgram Parse(ReadOnlySpan<byte> dxilContainerBytes)
    {
        var container = DxilContainerParser.Parse(dxilContainerBytes);
        var module = LlvmBitcodeReader.Read(container.BitcodeBytes);
        return DxilMetadataReflection.DecodeModule(container, module, allowNonRasterStages: false);
    }

    internal static DxilProgram ParseAnyStage(ReadOnlySpan<byte> dxilContainerBytes)
    {
        var container = DxilContainerParser.Parse(dxilContainerBytes);
        var module = LlvmBitcodeReader.Read(container.BitcodeBytes);
        return DxilMetadataReflection.DecodeModule(container, module, allowNonRasterStages: true);
    }

    internal static DxilReflectionInfo Reflect(ReadOnlySpan<byte> dxilContainerBytes) =>
        Parse(dxilContainerBytes).Reflection;

    internal static DxilReflectionInfo ReflectAnyStage(ReadOnlySpan<byte> dxilContainerBytes) =>
        ParseAnyStage(dxilContainerBytes).Reflection;

    internal static void ScanModuleCapabilities(
        LlvmModule module,
        List<DxilDynamicHeapAccess> dynamicHeapAccesses,
        ref bool usesSubgroupOps,
        ref bool usesMinPrecision16,
        ref bool usesDynamicHeaps) =>
        DxilMetadataReflection.ScanModuleCapabilities(
            module,
            dynamicHeapAccesses,
            ref usesSubgroupOps,
            ref usesMinPrecision16,
            ref usesDynamicHeaps);

    internal static string? TryGetMdString(LlvmModule module, int mdId) =>
        DxilMetadataReflection.TryGetMdString(module, mdId);

    internal static LlvmValue? TryGetMdValue(LlvmModule module, int mdId) =>
        DxilMetadataReflection.TryGetMdValue(module, mdId);

    internal static long? TryGetMdInt(LlvmModule module, int mdId) =>
        DxilMetadataReflection.TryGetMdInt(module, mdId);
}
