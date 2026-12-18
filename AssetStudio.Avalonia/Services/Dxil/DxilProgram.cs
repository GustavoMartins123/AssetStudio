using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio.Avalonia.Services.Dxbc;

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
        return DecodeModule(container, module, allowNonRasterStages: false);
    }

    internal static DxilProgram ParseAnyStage(ReadOnlySpan<byte> dxilContainerBytes)
    {
        var container = DxilContainerParser.Parse(dxilContainerBytes);
        var module = LlvmBitcodeReader.Read(container.BitcodeBytes);
        return DecodeModule(container, module, allowNonRasterStages: true);
    }

    internal static DxilReflectionInfo Reflect(ReadOnlySpan<byte> dxilContainerBytes) =>
        Parse(dxilContainerBytes).Reflection;

    internal static DxilReflectionInfo ReflectAnyStage(ReadOnlySpan<byte> dxilContainerBytes) =>
        ParseAnyStage(dxilContainerBytes).Reflection;

    private static DxilProgram DecodeModule(DxilContainer container, LlvmModule module, bool allowNonRasterStages)
    {
        var header = container.Header;
        if (!allowNonRasterStages && !header.IsSupportedGraphicsOrComputeStage)
        {
            throw new NotSupportedException($"DXIL shader kind '{header.ShaderKind}' (SM {header.ShaderModelMajor}.{header.ShaderModelMinor}) is not supported.");
        }

        // Cross-check !dx.shaderModel when present.
        int smMajor = header.ShaderModelMajor;
        int smMinor = header.ShaderModelMinor;
        DxilShaderKind shaderKind = header.ShaderKind;
        if (module.NamedMetadata.TryGetValue("dx.shaderModel", out var smNodes) && smNodes.Length > 0)
        {
            var smMd = module.GetMetadata(smNodes[0]);
            if (smMd is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 3 })
            {
                string? kindStr = TryGetMdString(module, smMd.Operands[0]);
                if (!string.IsNullOrEmpty(kindStr))
                {
                    shaderKind = ParseShaderModelKind(kindStr, shaderKind);
                }
                smMajor = (int)(TryGetMdInt(module, smMd.Operands[1]) ?? smMajor);
                smMinor = (int)(TryGetMdInt(module, smMd.Operands[2]) ?? smMinor);
            }
        }

        if (!allowNonRasterStages && shaderKind is not (DxilShaderKind.Pixel or DxilShaderKind.Vertex or DxilShaderKind.Geometry
            or DxilShaderKind.Hull or DxilShaderKind.Domain or DxilShaderKind.Compute))
        {
            throw new NotSupportedException($"DXIL shader kind '{shaderKind}' is not supported.");
        }
        if (smMajor != 6 || smMinor > 8)
        {
            throw new NotSupportedException($"Unsupported DXIL shader model {smMajor}.{smMinor}.");
        }

        int dxilMajor = header.DxilMajor;
        int dxilMinor = header.DxilMinor;
        if (module.NamedMetadata.TryGetValue("dx.version", out var verNodes) && verNodes.Length > 0)
        {
            var verMd = module.GetMetadata(verNodes[0]);
            if (verMd is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 2 })
            {
                dxilMajor = (int)(TryGetMdInt(module, verMd.Operands[0]) ?? dxilMajor);
                dxilMinor = (int)(TryGetMdInt(module, verMd.Operands[1]) ?? dxilMinor);
            }
        }

        // Parse !dx.typeAnnotations for CBuffer field reflection (used when RDEF is absent or stripped).
        var structFieldAnnotations = ParseTypeAnnotations(module);

        // Parse !dx.entryPoints
        LlvmFunction? entryFn = null;
        string entryName = "main";
        int sigListMdId = -1;
        int resListMdId = -1;
        int propsMdId = -1;

        if (module.NamedMetadata.TryGetValue("dx.entryPoints", out var epNodes) && epNodes.Length > 0)
        {
            if (!allowNonRasterStages && epNodes.Length > 1)
            {
                throw new NotSupportedException($"DXIL module with {epNodes.Length} entry points (library/multi-entry) is not supported.");
            }
            var epMd = module.GetMetadata(epNodes[0]);
            if (epMd is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 2 })
            {
                if (TryGetMdValue(module, epMd.Operands[0]) is LlvmFunction fn)
                {
                    entryFn = fn;
                }
                entryName = TryGetMdString(module, epMd.Operands[1]) ?? entryFn?.Name ?? "main";
                if (epMd.Operands.Length > 2) sigListMdId = epMd.Operands[2];
                if (epMd.Operands.Length > 3) resListMdId = epMd.Operands[3];
                if (epMd.Operands.Length > 4) propsMdId = epMd.Operands[4];
            }
        }

        // Fall back to first defined non-intrinsic function if entryPoints omitted function value.
        if (entryFn == null)
        {
            foreach (var f in module.Functions)
            {
                if (!f.IsDeclaration && f.BasicBlocks.Count > 0)
                {
                    entryFn = f;
                    if (!string.IsNullOrEmpty(f.Name)) entryName = f.Name;
                    break;
                }
            }
        }
        if (entryFn == null || entryFn.IsDeclaration || entryFn.BasicBlocks.Count == 0)
        {
            if (!allowNonRasterStages)
            {
                throw new InvalidDataException("DXIL bitcode does not contain a defined shader entry point function.");
            }
            entryFn = new LlvmFunction
            {
                Id = -1,
                TypeId = -1,
                Name = entryName,
                IsDeclaration = true
            };
        }

        // Extract shader properties (NumThreads, ShaderFlags).
        uint threadsX = container.Psv?.NumThreadsX ?? 0;
        uint threadsY = container.Psv?.NumThreadsY ?? 0;
        uint threadsZ = container.Psv?.NumThreadsZ ?? 0;
        ulong shaderFlags = container.FeatureFlags;

        if (propsMdId >= 0)
        {
            var propsMd = module.GetMetadata(propsMdId);
            if (propsMd is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode })
            {
                for (int i = 0; i + 1 < propsMd.Operands.Length; i += 2)
                {
                    long? tag = TryGetMdInt(module, propsMd.Operands[i]);
                    if (tag == 0) // kDxilShaderFlagsTag
                    {
                        shaderFlags |= unchecked((ulong)(TryGetMdInt(module, propsMd.Operands[i + 1]) ?? 0L));
                    }
                    else if (tag == 4) // kDxilNumThreadsTag
                    {
                        var ntMd = module.GetMetadata(propsMd.Operands[i + 1]);
                        if (ntMd is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 3 })
                        {
                            threadsX = (uint)(TryGetMdInt(module, ntMd.Operands[0]) ?? 1);
                            threadsY = (uint)(TryGetMdInt(module, ntMd.Operands[1]) ?? 1);
                            threadsZ = (uint)(TryGetMdInt(module, ntMd.Operands[2]) ?? 1);
                        }
                    }
                }
            }
        }
        if (shaderKind == DxilShaderKind.Compute)
        {
            threadsX = Math.Max(1u, threadsX);
            threadsY = Math.Max(1u, threadsY);
            threadsZ = Math.Max(1u, threadsZ);
        }

        // Parse signatures from !dx.entryPoints (or synthesize from container ISG1/OSG1 if omitted).
        var inputs = new List<DxilSignatureElement>();
        var outputs = new List<DxilSignatureElement>();
        var patchConstants = new List<DxilSignatureElement>();
        if (sigListMdId >= 0)
        {
            var sigMd = module.GetMetadata(sigListMdId);
            if (sigMd is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode })
            {
                if (sigMd.Operands.Length > 0) ParseSignatureList(module, sigMd.Operands[0], inputs);
                if (sigMd.Operands.Length > 1) ParseSignatureList(module, sigMd.Operands[1], outputs);
                if (sigMd.Operands.Length > 2) ParseSignatureList(module, sigMd.Operands[2], patchConstants);
            }
        }
        if (inputs.Count == 0 && container.InputSignatures.Count > 0)
        {
            SynthesizeSignaturesFromContainer(container.InputSignatures, inputs);
        }
        if (outputs.Count == 0 && container.OutputSignatures.Count > 0)
        {
            SynthesizeSignaturesFromContainer(container.OutputSignatures, outputs);
        }

        // Parse resources from !dx.resources (or entryPoints[3]).
        if (resListMdId < 0 && module.NamedMetadata.TryGetValue("dx.resources", out var resNodes) && resNodes.Length > 0)
        {
            resListMdId = resNodes[0];
        }

        var srvs = new List<DxilResourceDecl>();
        var uavs = new List<DxilResourceDecl>();
        var cbvs = new List<DxilResourceDecl>();
        var samplers = new List<DxilResourceDecl>();

        if (resListMdId >= 0)
        {
            var resMd = module.GetMetadata(resListMdId);
            if (resMd is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode })
            {
                if (resMd.Operands.Length > 0) ParseSrvTable(module, resMd.Operands[0], container.Rdef, srvs);
                if (resMd.Operands.Length > 1) ParseUavTable(module, resMd.Operands[1], container.Rdef, uavs);
                if (resMd.Operands.Length > 2) ParseCbvTable(module, resMd.Operands[2], container.Rdef, structFieldAnnotations, cbvs);
                if (resMd.Operands.Length > 3) ParseSamplerTable(module, resMd.Operands[3], container.Rdef, samplers);
            }
        }

        var dynamicHeapAccesses = new List<DxilDynamicHeapAccess>();
        bool usesSubgroupOps = (shaderFlags & DxilShaderFeatureFlags.SubgroupOps) != 0;
        bool usesMinPrecision16 = (shaderFlags & DxilShaderFeatureFlags.Native16BitOps) != 0;
        bool usesDynamicHeaps = (shaderFlags & (DxilShaderFeatureFlags.ResourceDescriptorHeapIndexing | DxilShaderFeatureFlags.SamplerDescriptorHeapIndexing)) != 0;

        ScanModuleCapabilities(module, dynamicHeapAccesses, ref usesSubgroupOps, ref usesMinPrecision16, ref usesDynamicHeaps);
        if (usesSubgroupOps) shaderFlags |= DxilShaderFeatureFlags.SubgroupOps;
        if (usesMinPrecision16) shaderFlags |= DxilShaderFeatureFlags.Native16BitOps;
        if (usesDynamicHeaps)
        {
            foreach (var acc in dynamicHeapAccesses)
            {
                shaderFlags |= acc.IsSamplerHeap
                    ? DxilShaderFeatureFlags.SamplerDescriptorHeapIndexing
                    : DxilShaderFeatureFlags.ResourceDescriptorHeapIndexing;
            }
        }

        uint maxOutputVerts = 0;
        uint maxOutputPrims = 0;
        if (shaderKind == DxilShaderKind.Mesh && propsMdId >= 0)
        {
            var propsMd = module.GetMetadata(propsMdId);
            if (propsMd is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode })
            {
                for (int i = 0; i + 1 < propsMd.Operands.Length; i += 2)
                {
                    long? tag = TryGetMdInt(module, propsMd.Operands[i]);
                    if (tag == 15) maxOutputVerts = (uint)(TryGetMdInt(module, propsMd.Operands[i + 1]) ?? 0); // kDxilMsMaxOutputVerticesTag
                    else if (tag == 16) maxOutputPrims = (uint)(TryGetMdInt(module, propsMd.Operands[i + 1]) ?? 0); // kDxilMsMaxOutputPrimitivesTag
                }
            }
        }

        shaderKind.TryToDxbcStage(out var dxbcStage);
        var effectiveHeader = header with { ShaderKind = shaderKind, ShaderModelMajor = smMajor, ShaderModelMinor = smMinor };
        var reflection = new DxilReflectionInfo(
            shaderKind,
            dxbcStage,
            smMajor,
            smMinor,
            dxilMajor,
            dxilMinor,
            entryName,
            threadsX,
            threadsY,
            threadsZ,
            shaderFlags,
            inputs,
            outputs,
            patchConstants,
            cbvs,
            srvs,
            uavs,
            samplers)
        {
            UsesDynamicDescriptorHeaps = usesDynamicHeaps,
            UsesSubgroupOps = usesSubgroupOps,
            UsesMinPrecision16 = usesMinPrecision16,
            MaxOutputVertices = maxOutputVerts,
            MaxOutputPrimitives = maxOutputPrims,
            StageDiagnostic = effectiveHeader.GetRasterSpirVDiagnostic(),
            DynamicHeapAccesses = dynamicHeapAccesses
        };

        return new DxilProgram(container, module, entryFn, reflection);
    }

    internal static void ScanModuleCapabilities(
        LlvmModule module,
        List<DxilDynamicHeapAccess> dynamicHeapAccesses,
        ref bool usesSubgroupOps,
        ref bool usesMinPrecision16,
        ref bool usesDynamicHeaps)
    {
        for (int t = 0; t < module.Types.Count; t++)
        {
            var ty = module.Types[t];
            if (ty.Kind == LlvmTypeKind.Half || (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth == 16))
            {
                usesMinPrecision16 = true;
                break;
            }
        }

        for (int f = 0; f < module.Functions.Count; f++)
        {
            var fn = module.Functions[f];
            if (fn.IsDeclaration) continue;
            for (int b = 0; b < fn.BasicBlocks.Count; b++)
            {
                var bb = fn.BasicBlocks[b];
                for (int i = 0; i < bb.Instructions.Count; i++)
                {
                    var inst = bb.Instructions[i];
                    if (inst.InstKind != LlvmInstKind.Call || inst.OperandValueIds.Length == 0) continue;
                    if ((uint)inst.CalleeValueId >= (uint)fn.LocalValues.Count) continue;
                    string callee = fn.LocalValues[inst.CalleeValueId].Name;
                    if (!callee.StartsWith("dx.op.", StringComparison.Ordinal)) continue;
                    if ((uint)inst.OperandValueIds[0] >= (uint)fn.LocalValues.Count) continue;
                    if (fn.LocalValues[inst.OperandValueIds[0]] is not LlvmConstantInt opConst) continue;
                    int dxOp = unchecked((int)opConst.SignedValue);

                    if (dxOp is >= 110 and <= 126)
                    {
                        usesSubgroupOps = true;
                    }
                    else if (dxOp == 218 && inst.OperandValueIds.Length >= 4) // CreateHandleFromHeap
                    {
                        usesDynamicHeaps = true;
                        bool hasConstIdx = TryReadConstInt(fn, inst.OperandValueIds[1], out int constIdx);
                        bool isSampler = TryReadConstInt(fn, inst.OperandValueIds[2], out int sVal) && sVal != 0;
                        bool nonUniform = TryReadConstInt(fn, inst.OperandValueIds[3], out int nuVal) && nuVal != 0;
                        dynamicHeapAccesses.Add(new DxilDynamicHeapAccess(isSampler, nonUniform, hasConstIdx, constIdx));
                    }
                }
            }
        }

        static bool TryReadConstInt(LlvmFunction fn, int id, out int value)
        {
            value = 0;
            if ((uint)id >= (uint)fn.LocalValues.Count) return false;
            var v = fn.LocalValues[id];
            if (v is LlvmConstantInt ci) { value = unchecked((int)ci.SignedValue); return true; }
            if (v.Kind == LlvmValueKind.ConstantNull) { value = 0; return true; }
            return false;
        }
    }

    private static DxilShaderKind ParseShaderModelKind(string kindStr, DxilShaderKind fallback) =>
        kindStr.ToLowerInvariant() switch
        {
            "ps" => DxilShaderKind.Pixel,
            "vs" => DxilShaderKind.Vertex,
            "gs" => DxilShaderKind.Geometry,
            "hs" => DxilShaderKind.Hull,
            "ds" => DxilShaderKind.Domain,
            "cs" => DxilShaderKind.Compute,
            "lib" => DxilShaderKind.Library,
            "ms" => DxilShaderKind.Mesh,
            "as" => DxilShaderKind.Amplification,
            _ => fallback
        };

    private static void ParseSignatureList(LlvmModule module, int listMdId, List<DxilSignatureElement> dst)
    {
        var listMd = module.GetMetadata(listMdId);
        if (listMd is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode })
        {
            return;
        }
        foreach (int elemMdId in listMd.Operands)
        {
            var elem = module.GetMetadata(elemMdId);
            if (elem is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 10 })
            {
                continue;
            }
            int id = (int)(TryGetMdInt(module, elem.Operands[0]) ?? dst.Count);
            string semName = TryGetMdString(module, elem.Operands[1]) ?? string.Empty;
            var compType = (DxilComponentType)(TryGetMdInt(module, elem.Operands[2]) ?? (long)DxilComponentType.F32);
            var semKind = (DxilSemanticKind)(TryGetMdInt(module, elem.Operands[3]) ?? 0L);

            var semIndices = new List<int>();
            var idxNode = module.GetMetadata(elem.Operands[4]);
            if (idxNode is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode })
            {
                foreach (int iOp in idxNode.Operands)
                {
                    if (TryGetMdInt(module, iOp) is { } sv) semIndices.Add((int)sv);
                }
            }
            if (semIndices.Count == 0) semIndices.Add(0);

            var interp = (DxilInterpolationMode)(TryGetMdInt(module, elem.Operands[5]) ?? 0L);
            int rows = (int)(TryGetMdInt(module, elem.Operands[6]) ?? 1L);
            int cols = (int)(TryGetMdInt(module, elem.Operands[7]) ?? 4L);
            int startRow = (int)(TryGetMdInt(module, elem.Operands[8]) ?? -1L);
            int startCol = (int)(TryGetMdInt(module, elem.Operands[9]) ?? 0L);
            int outputStream = 0;

            if (elem.Operands.Length > 10)
            {
                var extNode = module.GetMetadata(elem.Operands[10]);
                if (extNode is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode })
                {
                    for (int k = 0; k + 1 < extNode.Operands.Length; k += 2)
                    {
                        if (TryGetMdInt(module, extNode.Operands[k]) == 0) // OutputStream tag
                        {
                            outputStream = (int)(TryGetMdInt(module, extNode.Operands[k + 1]) ?? 0L);
                        }
                    }
                }
            }

            dst.Add(new DxilSignatureElement(
                id, semName, compType, semKind, semIndices.ToArray(), interp, rows, cols, startRow, startCol, outputStream));
        }
    }

    private static void SynthesizeSignaturesFromContainer(IReadOnlyList<DxbcSignatureElement> src, List<DxilSignatureElement> dst)
    {
        for (int i = 0; i < src.Count; i++)
        {
            var e = src[i];
            var compType = e.ComponentType switch
            {
                DxbcComponentType.UInt32 => DxilComponentType.U32,
                DxbcComponentType.SInt32 => DxilComponentType.I32,
                _ => DxilComponentType.F32
            };
            var semKind = e.SystemValue switch
            {
                DxbcSystemValue.Position => DxilSemanticKind.Position,
                DxbcSystemValue.Target => DxilSemanticKind.Target,
                DxbcSystemValue.Depth => DxilSemanticKind.Depth,
                DxbcSystemValue.VertexId => DxilSemanticKind.VertexID,
                DxbcSystemValue.InstanceId => DxilSemanticKind.InstanceID,
                DxbcSystemValue.IsFrontFace => DxilSemanticKind.IsFrontFace,
                DxbcSystemValue.PrimitiveId => DxilSemanticKind.PrimitiveID,
                DxbcSystemValue.SampleIndex => DxilSemanticKind.SampleIndex,
                DxbcSystemValue.RenderTargetArrayIndex => DxilSemanticKind.RenderTargetArrayIndex,
                DxbcSystemValue.ViewportArrayIndex => DxilSemanticKind.ViewportArrayIndex,
                _ => DxilSemanticKind.Arbitrary
            };
            int startCol = 0;
            int cols = 0;
            for (int c = 0; c < 4; c++)
            {
                if ((e.Mask & (1 << c)) != 0)
                {
                    if (cols == 0) startCol = c;
                    cols++;
                }
            }
            dst.Add(new DxilSignatureElement(
                i, e.SemanticName, compType, semKind, [(int)e.SemanticIndex],
                DxilInterpolationMode.Linear, 1, Math.Max(1, cols), (int)e.Register, startCol, (int)e.Stream));
        }
    }

    private static void ParseSrvTable(LlvmModule module, int tableMdId, DxilRdefInfo? rdef, List<DxilResourceDecl> dst)
    {
        var tableMd = module.GetMetadata(tableMdId);
        if (tableMd is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode }) return;

        foreach (int entryId in tableMd.Operands)
        {
            var e = module.GetMetadata(entryId);
            if (e is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 8 }) continue;

            uint rangeId = (uint)(TryGetMdInt(module, e.Operands[0]) ?? dst.Count);
            string name = TryGetMdString(module, e.Operands[2]) ?? string.Empty;
            uint space = (uint)(TryGetMdInt(module, e.Operands[3]) ?? 0);
            uint lower = (uint)(TryGetMdInt(module, e.Operands[4]) ?? 0);
            uint rangeSize = (uint)(TryGetMdInt(module, e.Operands[5]) ?? 1);
            var kind = (DxilResourceKind)(TryGetMdInt(module, e.Operands[6]) ?? 0);
            uint sampleCount = (uint)(TryGetMdInt(module, e.Operands[7]) ?? 0);

            DxilComponentType elemType = DxilComponentType.F32;
            uint stride = 0;
            if (e.Operands.Length > 8)
            {
                ParseResourceExtProps(module, e.Operands[8], ref elemType, ref stride);
            }
            if (string.IsNullOrEmpty(name))
            {
                name = FindRdefResourceName(rdef, DxilResourceClass.Srv, space, lower) ?? $"t{lower}";
            }

            dst.Add(new DxilResourceDecl(
                DxilResourceClass.Srv, rangeId, name, space, lower, rangeSize, kind, sampleCount,
                elemType, GloballyCoherent: false, HasCounter: false, IsRov: false, stride, SizeBytes: 0,
                DxilSamplerKind.Default, []));
        }
    }

    private static void ParseUavTable(LlvmModule module, int tableMdId, DxilRdefInfo? rdef, List<DxilResourceDecl> dst)
    {
        var tableMd = module.GetMetadata(tableMdId);
        if (tableMd is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode }) return;

        foreach (int entryId in tableMd.Operands)
        {
            var e = module.GetMetadata(entryId);
            if (e is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 10 }) continue;

            uint rangeId = (uint)(TryGetMdInt(module, e.Operands[0]) ?? dst.Count);
            string name = TryGetMdString(module, e.Operands[2]) ?? string.Empty;
            uint space = (uint)(TryGetMdInt(module, e.Operands[3]) ?? 0);
            uint lower = (uint)(TryGetMdInt(module, e.Operands[4]) ?? 0);
            uint rangeSize = (uint)(TryGetMdInt(module, e.Operands[5]) ?? 1);
            var kind = (DxilResourceKind)(TryGetMdInt(module, e.Operands[6]) ?? 0);
            bool coherent = (TryGetMdInt(module, e.Operands[7]) ?? 0) != 0;
            bool hasCounter = (TryGetMdInt(module, e.Operands[8]) ?? 0) != 0;
            bool isRov = (TryGetMdInt(module, e.Operands[9]) ?? 0) != 0;

            DxilComponentType elemType = DxilComponentType.F32;
            uint stride = 0;
            if (e.Operands.Length > 10)
            {
                ParseResourceExtProps(module, e.Operands[10], ref elemType, ref stride);
            }
            if (string.IsNullOrEmpty(name))
            {
                name = FindRdefResourceName(rdef, DxilResourceClass.Uav, space, lower) ?? $"u{lower}";
            }

            dst.Add(new DxilResourceDecl(
                DxilResourceClass.Uav, rangeId, name, space, lower, rangeSize, kind, SampleCount: 0,
                elemType, coherent, hasCounter, isRov, stride, SizeBytes: 0, DxilSamplerKind.Default, []));
        }
    }

    private static void ParseCbvTable(
        LlvmModule module,
        int tableMdId,
        DxilRdefInfo? rdef,
        Dictionary<string, List<DxilCBufferField>> typeAnnotations,
        List<DxilResourceDecl> dst)
    {
        var tableMd = module.GetMetadata(tableMdId);
        if (tableMd is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode }) return;

        foreach (int entryId in tableMd.Operands)
        {
            var e = module.GetMetadata(entryId);
            if (e is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 7 }) continue;

            uint rangeId = (uint)(TryGetMdInt(module, e.Operands[0]) ?? dst.Count);
            string? structTypeName = TryGetMdPointeeStructName(module, e.Operands[1]);
            string name = TryGetMdString(module, e.Operands[2]) ?? string.Empty;
            uint space = (uint)(TryGetMdInt(module, e.Operands[3]) ?? 0);
            uint lower = (uint)(TryGetMdInt(module, e.Operands[4]) ?? 0);
            uint rangeSize = (uint)(TryGetMdInt(module, e.Operands[5]) ?? 1);
            uint sizeBytes = (uint)(TryGetMdInt(module, e.Operands[6]) ?? 16);

            if (string.IsNullOrEmpty(name))
            {
                name = FindRdefResourceName(rdef, DxilResourceClass.CBuffer, space, lower)
                    ?? (!string.IsNullOrEmpty(structTypeName) ? structTypeName : $"cb{lower}");
            }

            IReadOnlyList<DxilCBufferField> fields = [];
            if (rdef != null)
            {
                foreach (var rdefCb in rdef.ConstantBuffers)
                {
                    if (rdefCb.Name.Equals(name, StringComparison.Ordinal))
                    {
                        fields = rdefCb.Fields;
                        break;
                    }
                }
            }
            if (fields.Count == 0 && !string.IsNullOrEmpty(structTypeName) && typeAnnotations.TryGetValue(structTypeName, out var annFields))
            {
                fields = annFields;
            }
            if (fields.Count == 0 && typeAnnotations.TryGetValue(name, out var annByName))
            {
                fields = annByName;
            }

            dst.Add(new DxilResourceDecl(
                DxilResourceClass.CBuffer, rangeId, name, space, lower, rangeSize, DxilResourceKind.CBuffer, SampleCount: 0,
                DxilComponentType.F32, GloballyCoherent: false, HasCounter: false, IsRov: false, StrideBytes: 0, sizeBytes,
                DxilSamplerKind.Default, fields));
        }
    }

    private static void ParseSamplerTable(LlvmModule module, int tableMdId, DxilRdefInfo? rdef, List<DxilResourceDecl> dst)
    {
        var tableMd = module.GetMetadata(tableMdId);
        if (tableMd is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode }) return;

        foreach (int entryId in tableMd.Operands)
        {
            var e = module.GetMetadata(entryId);
            if (e is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 7 }) continue;

            uint rangeId = (uint)(TryGetMdInt(module, e.Operands[0]) ?? dst.Count);
            string name = TryGetMdString(module, e.Operands[2]) ?? string.Empty;
            uint space = (uint)(TryGetMdInt(module, e.Operands[3]) ?? 0);
            uint lower = (uint)(TryGetMdInt(module, e.Operands[4]) ?? 0);
            uint rangeSize = (uint)(TryGetMdInt(module, e.Operands[5]) ?? 1);
            var samplerKind = (DxilSamplerKind)(TryGetMdInt(module, e.Operands[6]) ?? 0);

            if (string.IsNullOrEmpty(name))
            {
                name = FindRdefResourceName(rdef, DxilResourceClass.Sampler, space, lower) ?? $"s{lower}";
            }

            dst.Add(new DxilResourceDecl(
                DxilResourceClass.Sampler, rangeId, name, space, lower, rangeSize, DxilResourceKind.Sampler, SampleCount: 0,
                DxilComponentType.Invalid, GloballyCoherent: false, HasCounter: false, IsRov: false, StrideBytes: 0, SizeBytes: 0,
                samplerKind, []));
        }
    }

    private static void ParseResourceExtProps(LlvmModule module, int extMdId, ref DxilComponentType elemType, ref uint stride)
    {
        var extMd = module.GetMetadata(extMdId);
        if (extMd is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode }) return;
        for (int i = 0; i + 1 < extMd.Operands.Length; i += 2)
        {
            long? tag = TryGetMdInt(module, extMd.Operands[i]);
            long? val = TryGetMdInt(module, extMd.Operands[i + 1]);
            if (tag == 0 && val.HasValue) // kDxilTypedBufferElementTypeTag
            {
                elemType = (DxilComponentType)val.Value;
            }
            else if (tag == 1 && val.HasValue) // kDxilStructuredBufferElementStrideTag
            {
                stride = (uint)val.Value;
            }
        }
    }

    private static Dictionary<string, List<DxilCBufferField>> ParseTypeAnnotations(LlvmModule module)
    {
        var map = new Dictionary<string, List<DxilCBufferField>>(StringComparer.Ordinal);
        if (!module.NamedMetadata.TryGetValue("dx.typeAnnotations", out var roots))
        {
            return map;
        }

        foreach (int rootId in roots)
        {
            var root = module.GetMetadata(rootId);
            if (root is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 1 }) continue;
            // Tag 0 = Struct type annotations: [0, (%Struct* undef, !annNode), ...]
            if (TryGetMdInt(module, root.Operands[0]) != 0) continue;

            for (int i = 1; i + 1 < root.Operands.Length; i += 2)
            {
                var typeMd = module.GetMetadata(root.Operands[i]);
                if (typeMd is not { Kind: LlvmMetadataKind.Value }) continue;
                var valTy = module.GetType(typeMd.ValueTypeId);
                int structTyId = valTy.Kind == LlvmTypeKind.Pointer ? valTy.ElementTypeId : typeMd.ValueTypeId;
                var structTy = module.GetType(structTyId);
                if (structTy.Kind != LlvmTypeKind.Struct || string.IsNullOrEmpty(structTy.Name)) continue;

                var annNode = module.GetMetadata(root.Operands[i + 1]);
                if (annNode is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 1 }) continue;

                var fields = new List<DxilCBufferField>();
                for (int f = 1; f < annNode.Operands.Length; f++)
                {
                    var fieldAnn = module.GetMetadata(annNode.Operands[f]);
                    if (fieldAnn is not { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode }) continue;

                    string fieldName = $"field_{f - 1}";
                    int byteOffset = 0;
                    int rows = 1, cols = 4, arraySize = 1, paramType = 0;
                    bool isMatrix = false;

                    int memberIdx = f - 1;
                    if (memberIdx < structTy.MemberTypeIds.Length)
                    {
                        DescribeLlvmFieldType(module, structTy.MemberTypeIds[memberIdx], out rows, out cols, out arraySize, out paramType);
                    }

                    for (int t = 0; t + 1 < fieldAnn.Operands.Length; t += 2)
                    {
                        long? tag = TryGetMdInt(module, fieldAnn.Operands[t]);
                        if (tag == 6) // kDxilFieldAnnotationFieldNameTag
                        {
                            fieldName = TryGetMdString(module, fieldAnn.Operands[t + 1]) ?? fieldName;
                        }
                        else if (tag == 3) // kDxilFieldAnnotationCBufferOffsetTag
                        {
                            byteOffset = (int)(TryGetMdInt(module, fieldAnn.Operands[t + 1]) ?? 0L);
                        }
                        else if (tag == 2) // kDxilFieldAnnotationMatrixTag
                        {
                            var matNode = module.GetMetadata(fieldAnn.Operands[t + 1]);
                            if (matNode is { Kind: LlvmMetadataKind.Node or LlvmMetadataKind.DistinctNode, Operands.Length: >= 2 })
                            {
                                rows = (int)(TryGetMdInt(module, matNode.Operands[0]) ?? 4L);
                                cols = (int)(TryGetMdInt(module, matNode.Operands[1]) ?? 4L);
                                isMatrix = true;
                            }
                        }
                    }

                    int byteSize = rows * cols * 4 * Math.Max(1, arraySize);
                    fields.Add(new DxilCBufferField(fieldName, byteOffset, byteSize, rows, cols, isMatrix, arraySize, paramType));
                }

                map[structTy.Name] = fields;
            }
        }

        return map;
    }

    private static void DescribeLlvmFieldType(LlvmModule module, int typeId, out int rows, out int cols, out int arraySize, out int paramType)
    {
        rows = 1;
        cols = 1;
        arraySize = 1;
        paramType = 0;
        var ty = module.GetType(typeId);
        if (ty.Kind == LlvmTypeKind.Array)
        {
            arraySize = Math.Max(1, (int)ty.ElementCount);
            ty = module.GetType(ty.ElementTypeId);
        }
        if (ty.Kind == LlvmTypeKind.Vector)
        {
            cols = Math.Clamp((int)ty.ElementCount, 1, 4);
            ty = module.GetType(ty.ElementTypeId);
        }
        if (ty.Kind == LlvmTypeKind.Integer)
        {
            paramType = 2; // int/uint/bool
        }
    }

    private static string? FindRdefResourceName(DxilRdefInfo? rdef, DxilResourceClass resClass, uint space, uint bindPoint)
    {
        if (rdef == null) return null;
        foreach (var rb in rdef.ResourceBindings)
        {
            if (rb.Space != space || rb.BindPoint != bindPoint) continue;
            bool match = resClass switch
            {
                DxilResourceClass.CBuffer => rb.ShaderInputType == 0,
                DxilResourceClass.Sampler => rb.ShaderInputType == 3,
                DxilResourceClass.Srv => rb.ShaderInputType is 1 or 2 or 5 or 7,
                DxilResourceClass.Uav => rb.ShaderInputType is 4 or 6 or 8 or 9 or 10 or 11,
                _ => false
            };
            if (match && !string.IsNullOrEmpty(rb.Name))
            {
                return rb.Name;
            }
        }
        return null;
    }

    private static string? TryGetMdPointeeStructName(LlvmModule module, int mdId)
    {
        var md = module.GetMetadata(mdId);
        if (md is not { Kind: LlvmMetadataKind.Value } || md.ValueTypeId < 0) return null;
        var ty = module.GetType(md.ValueTypeId);
        if (ty.Kind == LlvmTypeKind.Pointer && ty.ElementTypeId >= 0)
        {
            var elem = module.GetType(ty.ElementTypeId);
            if (elem.Kind is LlvmTypeKind.Struct or LlvmTypeKind.OpaqueStruct && !string.IsNullOrEmpty(elem.Name))
            {
                return elem.Name;
            }
        }
        return null;
    }

    internal static string? TryGetMdString(LlvmModule module, int mdId)
    {
        var md = module.GetMetadata(mdId);
        return md is { Kind: LlvmMetadataKind.String } ? md.StringValue : null;
    }

    internal static LlvmValue? TryGetMdValue(LlvmModule module, int mdId)
    {
        var md = module.GetMetadata(mdId);
        if (md is not { Kind: LlvmMetadataKind.Value } || (uint)md.ValueId >= (uint)module.Values.Count) return null;
        return module.Values[md.ValueId];
    }

    internal static long? TryGetMdInt(LlvmModule module, int mdId)
    {
        var val = TryGetMdValue(module, mdId);
        if (val is LlvmConstantInt ci) return ci.SignedValue;
        if (val is { Kind: LlvmValueKind.ConstantNull }) return 0L;
        return null;
    }
}
