using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Emits stage inputs, outputs, BuiltIns, interpolation decorations, temp registers,
/// shadow-to-output flushes, and SPIR-V execution modes across all 6 SM4/SM5 shader stages.
/// </summary>
internal static class DxbcSpirVStageIoEmitter
{
    internal static uint GetExecutionModel(DxbcShaderStage stage) => stage switch
    {
        DxbcShaderStage.Vertex => SpirVExecutionModel.Vertex,
        DxbcShaderStage.Hull => SpirVExecutionModel.TessellationControl,
        DxbcShaderStage.Domain => SpirVExecutionModel.TessellationEvaluation,
        DxbcShaderStage.Geometry => SpirVExecutionModel.Geometry,
        DxbcShaderStage.Pixel => SpirVExecutionModel.Fragment,
        DxbcShaderStage.Compute => SpirVExecutionModel.GLCompute,
        _ => throw SpirVTranslationDiagnostics.UnsupportedStage("DXBC", stage.ToString())
    };

    internal static void DeclareStageIo(DxbcSpirVTranslationContext ctx)
    {
        switch (ctx.Program.Stage)
        {
            case DxbcShaderStage.Vertex:
                DeclareVertexIo(ctx);
                break;
            case DxbcShaderStage.Pixel:
                DeclarePixelIo(ctx);
                break;
            case DxbcShaderStage.Compute:
                DeclareComputeIo(ctx);
                break;
            case DxbcShaderStage.Geometry:
                DeclareGeometryIo(ctx);
                break;
            case DxbcShaderStage.Hull:
                DeclareHullIo(ctx);
                break;
            case DxbcShaderStage.Domain:
                DeclareDomainIo(ctx);
                break;
        }
    }

    internal static void DeclareTempRegisters(DxbcSpirVTranslationContext ctx)
    {
        var program = ctx.Program;
        int count = program.TempRegisterCount;
        foreach (var inst in program.Instructions)
        {
            foreach (var op in inst.Operands)
            {
                if (op.Type == DxbcOperandType.Temp && op.Indices.Length > 0)
                {
                    int idx = (int)op.Indices[0].Immediate;
                    if (idx + 1 > count) count = idx + 1;
                }
            }
        }
        ctx.TempVars = new uint[count];
        for (int i = 0; i < count; i++)
        {
            ctx.TempVars[i] = ctx.AllocShadowVec4();
        }

        foreach (var it in program.IndexableTemps)
        {
            uint len = Math.Max(1u, it.RegisterCount);
            uint arrType = ctx.GetArrayType(ctx.TVec4, len);
            uint ptrArr = ctx.GetPointerType(ctx.TempStorageClass, arrType);
            uint nullInit = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.ConstantNull, arrType, nullInit);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.TempVarTarget, SpirVOp.Variable, ptrArr, varId, ctx.TempStorageClass, nullInit);
            ctx.IndexableTemps[it.Index] = new DxbcSpirVIndexableTempInfo(varId, ctx.TempPtrVec4Type, len);
        }
    }

    internal static void FlushOutputs(DxbcSpirVTranslationContext ctx, DxbcSpirVOperandCodec codec)
    {
        if (ctx.InSubroutine) return;

        if (ctx.Program.Stage == DxbcShaderStage.Hull)
        {
            if (ctx.InHullPatchConstantPhase)
            {
                foreach (var outInfo in ctx.HsPatchOutputRegs.Values)
                {
                    uint val = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, val, outInfo.ShadowVarId);
                    if (outInfo.CompType == DxbcComponentType.UInt32) SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, outInfo.GlobalVarId, codec.Bitcast(ctx.TUvec4, val));
                    else if (outInfo.CompType == DxbcComponentType.SInt32) SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, outInfo.GlobalVarId, codec.Bitcast(ctx.TIvec4, val));
                    else SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, outInfo.GlobalVarId, val);
                }
            }
            else
            {
                uint invId = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TUint, invId, ctx.HsInvocationIdVar);
                if (ctx.HsOutPerVertexArrayVar != 0 && ctx.VsPositionShadowVar != 0)
                {
                    uint posVal = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, posVal, ctx.VsPositionShadowVar);
                    uint ptrPos = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.AccessChain, ctx.GetPointerType(SpirVStorageClass.Output, ctx.TVec4), ptrPos, ctx.HsOutPerVertexArrayVar, invId, ctx.CInt0);
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, ptrPos, posVal);
                }
                foreach (var outInfo in ctx.OutputRegs.Values)
                {
                    uint val = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, val, outInfo.ShadowVarId);
                    uint elemType = outInfo.CompType switch
                    {
                        DxbcComponentType.UInt32 => ctx.TUvec4,
                        DxbcComponentType.SInt32 => ctx.TIvec4,
                        _ => ctx.TVec4
                    };
                    uint ptrElem = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.AccessChain, ctx.GetPointerType(SpirVStorageClass.Output, elemType), ptrElem, outInfo.GlobalVarId, invId);
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, ptrElem, elemType == ctx.TVec4 ? val : codec.Bitcast(elemType, val));
                }
            }
            return;
        }

        if (ctx.Program.Stage is DxbcShaderStage.Vertex or DxbcShaderStage.Geometry or DxbcShaderStage.Domain)
        {
            if (ctx.VsPerVertexVar != 0 && ctx.VsPositionShadowVar != 0)
            {
                uint posVal = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, posVal, ctx.VsPositionShadowVar);
                if (ctx.Profile.FlipPositionY && ctx.Program.Stage is DxbcShaderStage.Vertex or DxbcShaderStage.Geometry or DxbcShaderStage.Domain)
                {
                    uint posY = _codecExtract(ctx, posVal, 1u);
                    uint negY = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.FNegate, ctx.TFloat, negY, posY);
                    uint flipped = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.CompositeInsert, ctx.TVec4, flipped, negY, posVal, 1u);
                    posVal = flipped;
                }
                uint ptrPos = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.AccessChain, ctx.GetPointerType(SpirVStorageClass.Output, ctx.TVec4), ptrPos, ctx.VsPerVertexVar, ctx.CInt0);
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, ptrPos, posVal);
            }
            if (ctx.OutLayerVar != 0 && ctx.OutLayerShadowVar != 0)
            {
                uint lv = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, lv, ctx.OutLayerShadowVar);
                uint lvi = codec.Bitcast(ctx.TIvec4, lv);
                uint sx = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.CompositeExtract, ctx.TInt, sx, lvi, 0u);
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, ctx.OutLayerVar, sx);
            }
            if (ctx.OutViewportVar != 0 && ctx.OutViewportShadowVar != 0)
            {
                uint vv = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, vv, ctx.OutViewportShadowVar);
                uint vvi = codec.Bitcast(ctx.TIvec4, vv);
                uint sx = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.CompositeExtract, ctx.TInt, sx, vvi, 0u);
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, ctx.OutViewportVar, sx);
            }
            if (ctx.OutClipDistVar != 0 && ctx.ClipDistOutRegs.Count > 0)
            {
                uint ptrFloat = ctx.GetPointerType(SpirVStorageClass.Output, ctx.TFloat);
                foreach (var (_, info) in ctx.ClipDistOutRegs)
                {
                    uint val = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, val, info.ShadowVarId);
                    uint idx = info.BaseIndex;
                    for (uint c = 0; c < 4; c++)
                    {
                        if ((info.Mask & (1 << (int)c)) == 0) continue;
                        uint f = ctx.AllocId();
                        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.CompositeExtract, ctx.TFloat, f, val, c);
                        uint ptr = ctx.AllocId();
                        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.AccessChain, ptrFloat, ptr, ctx.VsPerVertexVar, ctx.ConstS32(1), ctx.ConstU32(idx++));
                        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, ptr, f);
                    }
                }
            }
            if (ctx.OutCullDistVar != 0 && ctx.CullDistOutRegs.Count > 0)
            {
                int cullMember = ctx.OutClipDistVar != 0 ? 2 : 1;
                uint ptrFloat = ctx.GetPointerType(SpirVStorageClass.Output, ctx.TFloat);
                foreach (var (_, info) in ctx.CullDistOutRegs)
                {
                    uint val = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, val, info.ShadowVarId);
                    uint idx = info.BaseIndex;
                    for (uint c = 0; c < 4; c++)
                    {
                        if ((info.Mask & (1 << (int)c)) == 0) continue;
                        uint f = ctx.AllocId();
                        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.CompositeExtract, ctx.TFloat, f, val, c);
                        uint ptr = ctx.AllocId();
                        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.AccessChain, ptrFloat, ptr, ctx.VsPerVertexVar, ctx.ConstS32(cullMember), ctx.ConstU32(idx++));
                        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, ptr, f);
                    }
                }
            }
            ctx.FallbackMdi?.FlushVertexOrDomainDrawIndex(ctx);
        }

        if (ctx.Program.Stage == DxbcShaderStage.Pixel && ctx.PsCoverageOutVar != 0 && ctx.PsCoverageOutShadowVar != 0)
        {
            uint cv = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, cv, ctx.PsCoverageOutShadowVar);
            uint cvu = codec.Bitcast(ctx.TUvec4, cv);
            uint sx = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.CompositeExtract, ctx.TUint, sx, cvu, 0u);
            uint ptrOutMask = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.AccessChain, ctx.GetPointerType(SpirVStorageClass.Output, ctx.TUint), ptrOutMask, ctx.PsCoverageOutVar, ctx.CInt0);
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, ptrOutMask, sx);
        }

        foreach (var outInfo in ctx.OutputRegs.Values)
        {
            uint val = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TVec4, val, outInfo.ShadowVarId);
            if (outInfo.CompType == DxbcComponentType.UInt32)
            {
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, outInfo.GlobalVarId, codec.Bitcast(ctx.TUvec4, val));
            }
            else if (outInfo.CompType == DxbcComponentType.SInt32)
            {
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, outInfo.GlobalVarId, codec.Bitcast(ctx.TIvec4, val));
            }
            else
            {
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, outInfo.GlobalVarId, val);
            }
        }
    }

    internal static void EmitStageExecutionModes(DxbcSpirVTranslationContext ctx, uint mainFn)
    {
        var program = ctx.Program;
        if (program.Stage == DxbcShaderStage.Pixel)
        {
            ctx.Builder.EmitExecutionMode(mainFn, SpirVExecutionMode.OriginUpperLeft);
            if (ctx.PsDepthVar != 0)
            {
                ctx.Builder.EmitExecutionMode(mainFn, SpirVExecutionMode.DepthReplacing);
            }
        }
        else if (program.Stage == DxbcShaderStage.Compute)
        {
            uint tx = Math.Max(1u, program.ThreadsX);
            uint ty = Math.Max(1u, program.ThreadsY);
            uint tz = Math.Max(1u, program.ThreadsZ);
            ctx.Builder.EmitExecutionMode(mainFn, SpirVExecutionMode.LocalSize, tx, ty, tz);
        }
        else if (program.Stage == DxbcShaderStage.Geometry)
        {
            uint inPrim = program.GeometryInputPrimitive switch
            {
                DxbcPrimitiveTopologyType.Point => SpirVExecutionMode.InputPoints,
                DxbcPrimitiveTopologyType.Line => SpirVExecutionMode.InputLines,
                DxbcPrimitiveTopologyType.LineAdj => SpirVExecutionMode.InputLinesAdjacency,
                DxbcPrimitiveTopologyType.TriangleAdj => SpirVExecutionMode.InputTrianglesAdjacency,
                _ => SpirVExecutionMode.Triangles
            };
            uint outTopo = program.GeometryOutputTopology switch
            {
                DxbcOutputTopology.PointList => SpirVExecutionMode.OutputPoints,
                DxbcOutputTopology.LineStrip => SpirVExecutionMode.OutputLineStrip,
                _ => SpirVExecutionMode.OutputTriangleStrip
            };
            ctx.Builder.EmitExecutionMode(mainFn, inPrim);
            ctx.Builder.EmitExecutionMode(mainFn, SpirVExecutionMode.Invocations, 1u);
            ctx.Builder.EmitExecutionMode(mainFn, outTopo);
            ctx.Builder.EmitExecutionMode(mainFn, SpirVExecutionMode.OutputVertices, Math.Max(1u, program.GeometryMaxOutputVertices));
        }
        else if (program.Stage == DxbcShaderStage.Hull)
        {
            ctx.Builder.EmitExecutionMode(mainFn, SpirVExecutionMode.OutputVertices, Math.Max(1u, program.OutputControlPoints));
        }
        else if (program.Stage == DxbcShaderStage.Domain)
        {
            uint domMode = program.TessellatorDomain switch
            {
                DxbcTessellatorDomain.Quad => SpirVExecutionMode.Quads,
                DxbcTessellatorDomain.Isoline => SpirVExecutionMode.Isolines,
                _ => SpirVExecutionMode.Triangles
            };
            ctx.Builder.EmitExecutionMode(mainFn, domMode);
            uint spacingMode = program.TessellatorPartitioning switch
            {
                DxbcTessellatorPartitioning.FractionalEven => SpirVExecutionMode.SpacingFractionalEven,
                DxbcTessellatorPartitioning.FractionalOdd => SpirVExecutionMode.SpacingFractionalOdd,
                _ => SpirVExecutionMode.SpacingEqual
            };
            ctx.Builder.EmitExecutionMode(mainFn, spacingMode);
            uint orderMode = program.TessellatorOutputPrimitive == DxbcTessellatorOutputPrimitive.TriangleCcw
                ? SpirVExecutionMode.VertexOrderCcw
                : SpirVExecutionMode.VertexOrderCw;
            ctx.Builder.EmitExecutionMode(mainFn, orderMode);
        }
    }

    internal static uint DeclareBuiltInInput(DxbcSpirVTranslationContext ctx, uint typeId, uint builtIn)
    {
        uint ptr = ctx.GetPointerType(SpirVStorageClass.Input, typeId);
        uint varId = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptr, varId, SpirVStorageClass.Input);
        ctx.Decorate(varId, SpirVDecoration.BuiltIn, builtIn);
        ctx.InterfaceVars.Add(varId);
        return varId;
    }

    private static void DeclareVertexIo(DxbcSpirVTranslationContext ctx)
    {
        var seenRegs = new HashSet<uint>();
        foreach (var elem in ctx.Program.Inputs)
        {
            if (elem.SystemValue == DxbcSystemValue.VertexId || elem.SemanticName.Equals("SV_VertexID", StringComparison.OrdinalIgnoreCase))
            {
                ctx.VsVertexIndexVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.VertexIndex);
                ctx.VsVertexIndexReg = elem.Register;
                ctx.VsVertexIndexComp = FirstMaskComponent(elem.Mask);
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.InstanceId || elem.SemanticName.Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase))
            {
                ctx.VsInstanceIndexVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.InstanceIndex);
                ctx.VsInstanceIndexReg = elem.Register;
                ctx.VsInstanceIndexComp = FirstMaskComponent(elem.Mask);
                continue;
            }
            if (!seenRegs.Add(elem.Register))
            {
                continue;
            }

            uint vecType = elem.ComponentType switch
            {
                DxbcComponentType.UInt32 => ctx.TUvec4,
                DxbcComponentType.SInt32 => ctx.TIvec4,
                _ => ctx.TVec4
            };
            uint ptrIn = ctx.GetPointerType(SpirVStorageClass.Input, vecType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrIn, varId, SpirVStorageClass.Input);
            ctx.EmitName(varId, $"in_{elem.SemanticName}{elem.SemanticIndex}");
            ctx.Decorate(varId, SpirVDecoration.Location, elem.Register);
            ctx.InterfaceVars.Add(varId);
            ctx.InputRegs[elem.Register] = new DxbcSpirVInputRegInfo(elem.Register, varId, elem.ComponentType);
        }

        DeclarePerVertexOutputBlock(ctx);

        DeclareRasterizerStageOutputs(ctx, isVertexOrDomain: true);
        ctx.FallbackMdi?.DeclareVertexOrDomainOutputIo(ctx);
    }

    private static void DeclarePerVertexOutputBlock(DxbcSpirVTranslationContext ctx)
    {
        uint clipCount = 0u;
        uint cullCount = 0u;
        foreach (var elem in ctx.Program.Outputs)
        {
            byte mask = elem.Mask == 0 ? (byte)0xF : elem.Mask;
            uint count = (uint)System.Numerics.BitOperations.PopCount(mask);
            if (elem.SystemValue == DxbcSystemValue.ClipDistance || elem.SemanticName.Equals("SV_ClipDistance", StringComparison.OrdinalIgnoreCase))
            {
                uint shadow = ctx.AllocShadowVec4();
                ctx.ClipDistOutRegs[elem.Register] = (shadow, clipCount, mask);
                clipCount += count;
            }
            else if (elem.SystemValue == DxbcSystemValue.CullDistance || elem.SemanticName.Equals("SV_CullDistance", StringComparison.OrdinalIgnoreCase))
            {
                uint shadow = ctx.AllocShadowVec4();
                ctx.CullDistOutRegs[elem.Register] = (shadow, cullCount, mask);
                cullCount += count;
            }
        }

        uint perVertStruct = ctx.AllocId();
        Span<uint> members = stackalloc uint[3];
        int memberCount = 0;
        members[memberCount++] = ctx.TVec4;
        uint clipMember = uint.MaxValue;
        uint cullMember = uint.MaxValue;
        if (clipCount > 0u)
        {
            if (!ctx.Profile.SupportsClipDistance)
            {
                throw SpirVTranslationDiagnostics.CapabilityRequired(
                    ctx.StageName,
                    "shaderClipDistance",
                    "Vulkan device does not support shaderClipDistance required by SV_ClipDistance.");
            }
            ctx.AddCapability(SpirVCapability.ClipDistance);
            clipMember = (uint)memberCount;
            members[memberCount++] = ctx.GetArrayType(ctx.TFloat, clipCount);
            ctx.OutClipDistCount = clipCount;
        }
        if (cullCount > 0u)
        {
            if (!ctx.Profile.SupportsCullDistance)
            {
                throw SpirVTranslationDiagnostics.CapabilityRequired(
                    ctx.StageName,
                    "shaderCullDistance",
                    "Vulkan device does not support shaderCullDistance required by SV_CullDistance.");
            }
            ctx.AddCapability(SpirVCapability.CullDistance);
            cullMember = (uint)memberCount;
            members[memberCount++] = ctx.GetArrayType(ctx.TFloat, cullCount);
            ctx.OutCullDistCount = cullCount;
        }
        SpirVModuleBuilder.EmitPrefixed(ctx.Types, SpirVOp.TypeStruct, perVertStruct, members[..memberCount]);
        ctx.Decorate(perVertStruct, SpirVDecoration.Block);
        ctx.MemberDecorate(perVertStruct, 0u, SpirVDecoration.BuiltIn, SpirVBuiltIn.Position);
        if (clipMember != uint.MaxValue)
        {
            ctx.MemberDecorate(perVertStruct, clipMember, SpirVDecoration.BuiltIn, SpirVBuiltIn.ClipDistance);
        }
        if (cullMember != uint.MaxValue)
        {
            ctx.MemberDecorate(perVertStruct, cullMember, SpirVDecoration.BuiltIn, SpirVBuiltIn.CullDistance);
        }
        uint ptrPerVert = ctx.GetPointerType(SpirVStorageClass.Output, perVertStruct);
        ctx.VsPerVertexVar = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrPerVert, ctx.VsPerVertexVar, SpirVStorageClass.Output);
        if (clipMember != uint.MaxValue) ctx.OutClipDistVar = ctx.VsPerVertexVar;
        if (cullMember != uint.MaxValue) ctx.OutCullDistVar = ctx.VsPerVertexVar;
        ctx.InterfaceVars.Add(ctx.VsPerVertexVar);
        ctx.VsPositionShadowVar = ctx.AllocShadowVec4();
    }

    private static void DeclareRasterizerStageOutputs(DxbcSpirVTranslationContext ctx, bool isVertexOrDomain)
    {
        var seenOutRegs = new HashSet<uint>();
        foreach (var elem in ctx.Program.Outputs)
        {
            if (elem.SystemValue == DxbcSystemValue.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
            {
                ctx.VsPositionReg = elem.Register;
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.RenderTargetArrayIndex || elem.SemanticName.Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.OutLayerVar == 0)
                {
                    if (isVertexOrDomain)
                    {
                        if (!ctx.Profile.SupportsShaderOutputLayer)
                        {
                            throw SpirVTranslationDiagnostics.CapabilityRequired(
                                ctx.StageName,
                                "shaderOutputLayer",
                                "Vulkan device does not support vertex/domain shader SV_RenderTargetArrayIndex (shaderOutputLayer / VK_EXT_shader_viewport_index_layer).");
                        }
                        if (ctx.Profile.MaxSpirVVersion >= SpirVConstants.Version15)
                        {
                            ctx.RequireSpirVVersion(SpirVConstants.Version15);
                            ctx.AddCapability(SpirVCapability.ShaderLayer);
                        }
                        else
                        {
                            ctx.AddExtension(SpirVConstants.ExtShaderViewportIndexLayer);
                            ctx.AddCapability(SpirVCapability.ShaderViewportIndexLayerEXT);
                        }
                    }
                    uint ptrOutInt = ctx.GetPointerType(SpirVStorageClass.Output, ctx.TInt);
                    ctx.OutLayerVar = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrOutInt, ctx.OutLayerVar, SpirVStorageClass.Output);
                    ctx.Decorate(ctx.OutLayerVar, SpirVDecoration.BuiltIn, SpirVBuiltIn.Layer);
                    ctx.InterfaceVars.Add(ctx.OutLayerVar);
                    ctx.OutLayerShadowVar = ctx.AllocShadowVec4();
                }
                ctx.OutLayerReg = elem.Register;
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.ViewportArrayIndex || elem.SemanticName.Equals("SV_ViewportArrayIndex", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.OutViewportVar == 0)
                {
                    if (isVertexOrDomain)
                    {
                        if (!ctx.Profile.SupportsShaderOutputViewportIndex)
                        {
                            throw SpirVTranslationDiagnostics.CapabilityRequired(
                                ctx.StageName,
                                "shaderOutputViewportIndex",
                                "Vulkan device does not support vertex/domain shader SV_ViewportArrayIndex (shaderOutputViewportIndex / VK_EXT_shader_viewport_index_layer).");
                        }
                        if (ctx.Profile.MaxSpirVVersion >= SpirVConstants.Version15)
                        {
                            ctx.RequireSpirVVersion(SpirVConstants.Version15);
                            ctx.AddCapability(SpirVCapability.ShaderViewportIndex);
                        }
                        else
                        {
                            ctx.AddExtension(SpirVConstants.ExtShaderViewportIndexLayer);
                            ctx.AddCapability(SpirVCapability.ShaderViewportIndexLayerEXT);
                        }
                    }
                    else
                    {
                        if (!ctx.Profile.SupportsMultiViewport)
                        {
                            throw SpirVTranslationDiagnostics.CapabilityRequired(
                                ctx.StageName,
                                "multiViewport",
                                "Vulkan device does not support multiViewport required by SV_ViewportArrayIndex.");
                        }
                        ctx.AddCapability(SpirVCapability.MultiViewport);
                    }
                    uint ptrOutInt = ctx.GetPointerType(SpirVStorageClass.Output, ctx.TInt);
                    ctx.OutViewportVar = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrOutInt, ctx.OutViewportVar, SpirVStorageClass.Output);
                    ctx.Decorate(ctx.OutViewportVar, SpirVDecoration.BuiltIn, SpirVBuiltIn.ViewportIndex);
                    ctx.InterfaceVars.Add(ctx.OutViewportVar);
                    ctx.OutViewportShadowVar = ctx.AllocShadowVec4();
                }
                ctx.OutViewportReg = elem.Register;
                continue;
            }
            if (elem.SystemValue is DxbcSystemValue.ClipDistance or DxbcSystemValue.CullDistance)
            {
                continue;
            }
            if (!seenOutRegs.Add(elem.Register))
            {
                continue;
            }
            uint vecType = elem.ComponentType switch
            {
                DxbcComponentType.UInt32 => ctx.TUvec4,
                DxbcComponentType.SInt32 => ctx.TIvec4,
                _ => ctx.TVec4
            };
            uint ptrOut = ctx.GetPointerType(SpirVStorageClass.Output, vecType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrOut, varId, SpirVStorageClass.Output);
            ctx.Decorate(varId, SpirVDecoration.Location, elem.Register);
            if (elem.ComponentType is DxbcComponentType.UInt32 or DxbcComponentType.SInt32)
            {
                ctx.Decorate(varId, SpirVDecoration.Flat);
            }
            ctx.InterfaceVars.Add(varId);
            uint shadow = ctx.AllocShadowVec4();
            ctx.OutputRegs[elem.Register] = new DxbcSpirVOutputRegInfo(elem.Register, varId, shadow, elem.ComponentType);
        }
    }

    private static void DeclareIndexedStageInputs(DxbcSpirVTranslationContext ctx, uint arrayLength)
    {
        uint len = Math.Max(1u, arrayLength);
        var seen = new HashSet<uint>();
        foreach (var elem in ctx.Program.Inputs)
        {
            if (elem.SystemValue == DxbcSystemValue.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.InPerVertexArrayVar == 0)
                {
                    uint perVertStruct = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.TypeStruct, perVertStruct, ctx.TVec4);
                    ctx.Decorate(perVertStruct, SpirVDecoration.Block);
                    ctx.MemberDecorate(perVertStruct, 0u, SpirVDecoration.BuiltIn, SpirVBuiltIn.Position);
                    uint pvArrType = ctx.GetArrayType(perVertStruct, len);
                    uint pvPtrArr = ctx.GetPointerType(SpirVStorageClass.Input, pvArrType);
                    ctx.InPerVertexArrayVar = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, pvPtrArr, ctx.InPerVertexArrayVar, SpirVStorageClass.Input);
                    ctx.InterfaceVars.Add(ctx.InPerVertexArrayVar);
                }
                ctx.InPositionReg = elem.Register;
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.PrimitiveId || elem.SemanticName.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.StagePrimIdVar == 0) ctx.StagePrimIdVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.PrimitiveId);
                continue;
            }
            if (!seen.Add(elem.Register)) continue;

            uint vecType = elem.ComponentType switch
            {
                DxbcComponentType.UInt32 => ctx.TUvec4,
                DxbcComponentType.SInt32 => ctx.TIvec4,
                _ => ctx.TVec4
            };
            uint arrType = ctx.GetArrayType(vecType, len);
            uint ptrArr = ctx.GetPointerType(SpirVStorageClass.Input, arrType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrArr, varId, SpirVStorageClass.Input);
            ctx.Decorate(varId, SpirVDecoration.Location, elem.Register);
            ctx.InterfaceVars.Add(varId);
            ctx.IndexedInputRegs[elem.Register] = new DxbcSpirVInputRegInfo(elem.Register, varId, elem.ComponentType);
        }
    }

    private static void DeclareGeometryIo(DxbcSpirVTranslationContext ctx)
    {
        ctx.AddCapability(SpirVCapability.Geometry);
        uint inVerts = ctx.Program.GeometryInputPrimitive switch
        {
            DxbcPrimitiveTopologyType.Point => 1u,
            DxbcPrimitiveTopologyType.Line => 2u,
            DxbcPrimitiveTopologyType.LineAdj => 4u,
            DxbcPrimitiveTopologyType.TriangleAdj => 6u,
            _ => 3u
        };
        DeclareIndexedStageInputs(ctx, inVerts);

        foreach (var inst in ctx.Program.Instructions)
        {
            foreach (var op in inst.Operands)
            {
                if (op.Type == DxbcOperandType.InputPrimitiveId && ctx.StagePrimIdVar == 0)
                    ctx.StagePrimIdVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.PrimitiveId);
                else if (op.Type == DxbcOperandType.InputGsInstanceId && ctx.HsInvocationIdVar == 0)
                    ctx.HsInvocationIdVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.InvocationId);
            }
        }

        DeclarePerVertexOutputBlock(ctx);

        DeclareRasterizerStageOutputs(ctx, isVertexOrDomain: false);
    }

    private static void DeclareDomainIo(DxbcSpirVTranslationContext ctx)
    {
        ctx.AddCapability(SpirVCapability.Tessellation);
        uint inCp = Math.Max(1u, ctx.Program.InputControlPoints);
        DeclareIndexedStageInputs(ctx, inCp);
        ctx.DsTessCoordVar = DeclareBuiltInInput(ctx, ctx.TVec3, SpirVBuiltIn.TessCoord);

        uint outerIdx = 0u, innerIdx = 0u;
        var seenPc = new HashSet<uint>();
        foreach (var elem in ctx.Program.PatchConstants)
        {
            if (elem.SystemValue is DxbcSystemValue.FinalTriEdgeTessFactor or DxbcSystemValue.FinalQuadEdgeTessFactor or DxbcSystemValue.FinalLineDetailTessFactor
                || elem.SemanticName.Equals("SV_TessFactor", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.TessLevelOuterInVar == 0)
                {
                    uint arr = ctx.GetArrayType(ctx.TFloat, 4u);
                    ctx.TessLevelOuterInVar = DeclareBuiltInInput(ctx, arr, SpirVBuiltIn.TessLevelOuter);
                    ctx.Decorate(ctx.TessLevelOuterInVar, SpirVDecoration.Patch);
                }
                byte mask = elem.Mask == 0 ? (byte)0xF : elem.Mask;
                for (uint c = 0; c < 4; c++)
                {
                    if ((mask & (1 << (int)c)) != 0)
                    {
                        ctx.PatchInputTessFactorMap[(elem.Register, c)] = (true, Math.Min(3u, outerIdx++));
                    }
                }
                continue;
            }
            if (elem.SystemValue is DxbcSystemValue.FinalTriInsideTessFactor or DxbcSystemValue.FinalQuadInsideTessFactor or DxbcSystemValue.FinalLineDensityTessFactor
                || elem.SemanticName.Equals("SV_InsideTessFactor", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.TessLevelInnerInVar == 0)
                {
                    uint arr = ctx.GetArrayType(ctx.TFloat, 2u);
                    ctx.TessLevelInnerInVar = DeclareBuiltInInput(ctx, arr, SpirVBuiltIn.TessLevelInner);
                    ctx.Decorate(ctx.TessLevelInnerInVar, SpirVDecoration.Patch);
                }
                byte mask = elem.Mask == 0 ? (byte)0xF : elem.Mask;
                for (uint c = 0; c < 4; c++)
                {
                    if ((mask & (1 << (int)c)) != 0)
                    {
                        ctx.PatchInputTessFactorMap[(elem.Register, c)] = (false, Math.Min(1u, innerIdx++));
                    }
                }
                continue;
            }
            if (!seenPc.Add(elem.Register)) continue;
            uint vecType = elem.ComponentType switch
            {
                DxbcComponentType.UInt32 => ctx.TUvec4,
                DxbcComponentType.SInt32 => ctx.TIvec4,
                _ => ctx.TVec4
            };
            uint ptr = ctx.GetPointerType(SpirVStorageClass.Input, vecType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptr, varId, SpirVStorageClass.Input);
            ctx.Decorate(varId, SpirVDecoration.Patch);
            ctx.Decorate(varId, SpirVDecoration.Location, elem.Register);
            ctx.InterfaceVars.Add(varId);
            ctx.PatchInputRegs[elem.Register] = new DxbcSpirVInputRegInfo(elem.Register, varId, elem.ComponentType);
        }

        foreach (var inst in ctx.Program.Instructions)
        {
            foreach (var op in inst.Operands)
            {
                if (op.Type == DxbcOperandType.InputPrimitiveId && ctx.StagePrimIdVar == 0)
                    ctx.StagePrimIdVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.PrimitiveId);
            }
        }

        DeclarePerVertexOutputBlock(ctx);

        DeclareRasterizerStageOutputs(ctx, isVertexOrDomain: true);
        ctx.FallbackMdi?.DeclareVertexOrDomainOutputIo(ctx);
    }

    private static void DeclareHullIo(DxbcSpirVTranslationContext ctx)
    {
        ctx.AddCapability(SpirVCapability.Tessellation);
        uint inCp = Math.Max(1u, ctx.Program.InputControlPoints);
        uint outCp = Math.Max(1u, ctx.Program.OutputControlPoints);
        DeclareIndexedStageInputs(ctx, inCp);
        ctx.HsInvocationIdVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.InvocationId);

        foreach (var inst in ctx.Program.Instructions)
        {
            foreach (var op in inst.Operands)
            {
                if (op.Type == DxbcOperandType.InputPrimitiveId && ctx.StagePrimIdVar == 0)
                    ctx.StagePrimIdVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.PrimitiveId);
            }
        }

        // Control point outputs (array of outCp)
        var seenOut = new HashSet<uint>();
        foreach (var elem in ctx.Program.Outputs)
        {
            if (elem.SystemValue == DxbcSystemValue.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.HsOutPerVertexArrayVar == 0)
                {
                    uint perVertStruct = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.TypeStruct, perVertStruct, ctx.TVec4);
                    ctx.Decorate(perVertStruct, SpirVDecoration.Block);
                    ctx.MemberDecorate(perVertStruct, 0u, SpirVDecoration.BuiltIn, SpirVBuiltIn.Position);
                    uint pvOutArrType = ctx.GetArrayType(perVertStruct, outCp);
                    uint pvOutPtrArr = ctx.GetPointerType(SpirVStorageClass.Output, pvOutArrType);
                    ctx.HsOutPerVertexArrayVar = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, pvOutPtrArr, ctx.HsOutPerVertexArrayVar, SpirVStorageClass.Output);
                    ctx.InterfaceVars.Add(ctx.HsOutPerVertexArrayVar);
                    ctx.VsPositionShadowVar = ctx.AllocShadowVec4();
                }
                ctx.HsOutPositionReg = elem.Register;
                continue;
            }
            if (!seenOut.Add(elem.Register)) continue;
            uint vecType = elem.ComponentType switch
            {
                DxbcComponentType.UInt32 => ctx.TUvec4,
                DxbcComponentType.SInt32 => ctx.TIvec4,
                _ => ctx.TVec4
            };
            uint arrType = ctx.GetArrayType(vecType, outCp);
            uint ptrArr = ctx.GetPointerType(SpirVStorageClass.Output, arrType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrArr, varId, SpirVStorageClass.Output);
            ctx.Decorate(varId, SpirVDecoration.Location, elem.Register);
            ctx.InterfaceVars.Add(varId);
            ctx.HsOutputArrayRegs[elem.Register] = varId;
            uint shadow = ctx.AllocShadowVec4();
            ctx.OutputRegs[elem.Register] = new DxbcSpirVOutputRegInfo(elem.Register, varId, shadow, elem.ComponentType);
        }

        // Patch constant outputs (TessLevelOuter, TessLevelInner, and Patch varyings)
        uint outerIdx = 0u, innerIdx = 0u;
        var seenPc = new HashSet<uint>();
        foreach (var elem in ctx.Program.PatchConstants)
        {
            if (elem.SystemValue is DxbcSystemValue.FinalTriEdgeTessFactor or DxbcSystemValue.FinalQuadEdgeTessFactor or DxbcSystemValue.FinalLineDetailTessFactor
                || elem.SemanticName.Equals("SV_TessFactor", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.TessLevelOuterOutVar == 0)
                {
                    uint arr = ctx.GetArrayType(ctx.TFloat, 4u);
                    uint outerPtr = ctx.GetPointerType(SpirVStorageClass.Output, arr);
                    ctx.TessLevelOuterOutVar = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, outerPtr, ctx.TessLevelOuterOutVar, SpirVStorageClass.Output);
                    ctx.Decorate(ctx.TessLevelOuterOutVar, SpirVDecoration.Patch);
                    ctx.Decorate(ctx.TessLevelOuterOutVar, SpirVDecoration.BuiltIn, SpirVBuiltIn.TessLevelOuter);
                    ctx.InterfaceVars.Add(ctx.TessLevelOuterOutVar);
                }
                byte mask = elem.Mask == 0 ? (byte)0xF : elem.Mask;
                for (uint c = 0; c < 4; c++)
                {
                    if ((mask & (1 << (int)c)) != 0)
                    {
                        ctx.HsPatchOutputTessFactorMap[(elem.Register, c)] = (true, Math.Min(3u, outerIdx++));
                    }
                }
                continue;
            }
            if (elem.SystemValue is DxbcSystemValue.FinalTriInsideTessFactor or DxbcSystemValue.FinalQuadInsideTessFactor or DxbcSystemValue.FinalLineDensityTessFactor
                || elem.SemanticName.Equals("SV_InsideTessFactor", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.TessLevelInnerOutVar == 0)
                {
                    uint arr = ctx.GetArrayType(ctx.TFloat, 2u);
                    uint innerPtr = ctx.GetPointerType(SpirVStorageClass.Output, arr);
                    ctx.TessLevelInnerOutVar = ctx.AllocId();
                    SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, innerPtr, ctx.TessLevelInnerOutVar, SpirVStorageClass.Output);
                    ctx.Decorate(ctx.TessLevelInnerOutVar, SpirVDecoration.Patch);
                    ctx.Decorate(ctx.TessLevelInnerOutVar, SpirVDecoration.BuiltIn, SpirVBuiltIn.TessLevelInner);
                    ctx.InterfaceVars.Add(ctx.TessLevelInnerOutVar);
                }
                byte mask = elem.Mask == 0 ? (byte)0xF : elem.Mask;
                for (uint c = 0; c < 4; c++)
                {
                    if ((mask & (1 << (int)c)) != 0)
                    {
                        ctx.HsPatchOutputTessFactorMap[(elem.Register, c)] = (false, Math.Min(1u, innerIdx++));
                    }
                }
                continue;
            }
            if (!seenPc.Add(elem.Register)) continue;
            uint vecType = elem.ComponentType switch
            {
                DxbcComponentType.UInt32 => ctx.TUvec4,
                DxbcComponentType.SInt32 => ctx.TIvec4,
                _ => ctx.TVec4
            };
            uint ptr = ctx.GetPointerType(SpirVStorageClass.Output, vecType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptr, varId, SpirVStorageClass.Output);
            ctx.Decorate(varId, SpirVDecoration.Patch);
            ctx.Decorate(varId, SpirVDecoration.Location, elem.Register);
            ctx.InterfaceVars.Add(varId);
            uint shadow = ctx.AllocShadowVec4();
            ctx.HsPatchOutputRegs[elem.Register] = new DxbcSpirVOutputRegInfo(elem.Register, varId, shadow, elem.ComponentType);
        }
    }

    private static void DeclarePixelIo(DxbcSpirVTranslationContext ctx)
    {
        var declByReg = new Dictionary<uint, DxbcInputDecl>();
        foreach (var d in ctx.Program.InputDeclarations)
        {
            declByReg[d.Register] = d;
        }

        var seenRegs = new HashSet<uint>();
        foreach (var elem in ctx.Program.Inputs)
        {
            if (elem.SystemValue == DxbcSystemValue.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.PsFragCoordVar == 0)
                {
                    ctx.PsFragCoordVar = DeclareBuiltInInput(ctx, ctx.TVec4, SpirVBuiltIn.FragCoord);
                }
                ctx.PsFragCoordReg = elem.Register;
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.IsFrontFace || elem.SemanticName.Equals("SV_IsFrontFace", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.PsFrontFacingVar == 0)
                {
                    ctx.PsFrontFacingVar = DeclareBuiltInInput(ctx, ctx.TBool, SpirVBuiltIn.FrontFacing);
                }
                ctx.PsFrontFacingReg = elem.Register;
                ctx.PsFrontFacingComp = FirstMaskComponent(elem.Mask);
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.SampleIndex || elem.SemanticName.Equals("SV_SampleIndex", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.PsSampleIdVar == 0)
                {
                    if (!ctx.Profile.SupportsSampleRateShading)
                    {
                        throw SpirVTranslationDiagnostics.CapabilityRequired(
                            ctx.StageName,
                            "sampleRateShading",
                            "Vulkan device does not support sampleRateShading required by SV_SampleIndex.");
                    }
                    ctx.AddCapability(SpirVCapability.SampleRateShading);
                    ctx.PsSampleIdVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.SampleId);
                    ctx.Decorate(ctx.PsSampleIdVar, SpirVDecoration.Flat);
                }
                ctx.PsSampleIdReg = elem.Register;
                ctx.PsSampleIdComp = FirstMaskComponent(elem.Mask);
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.PrimitiveId || elem.SemanticName.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.PsPrimIdVar == 0)
                {
                    if (!ctx.Profile.SupportsGeometryShader)
                    {
                        throw SpirVTranslationDiagnostics.CapabilityRequired(
                            ctx.StageName,
                            "geometryShader",
                            "Vulkan device does not support geometryShader required for fragment shader SV_PrimitiveID.");
                    }
                    ctx.AddCapability(SpirVCapability.Geometry);
                    ctx.PsPrimIdVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.PrimitiveId);
                    ctx.Decorate(ctx.PsPrimIdVar, SpirVDecoration.Flat);
                }
                ctx.PsPrimIdReg = elem.Register;
                ctx.PsPrimIdComp = FirstMaskComponent(elem.Mask);
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.Coverage || elem.SemanticName.Equals("SV_Coverage", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.PsCoverageInVar == 0)
                {
                    uint arr = ctx.GetArrayType(ctx.TUint, 1u);
                    ctx.PsCoverageInVar = DeclareBuiltInInput(ctx, arr, SpirVBuiltIn.SampleMask);
                }
                continue;
            }
            if (!seenRegs.Add(elem.Register))
            {
                continue;
            }

            uint vecType = elem.ComponentType switch
            {
                DxbcComponentType.UInt32 => ctx.TUvec4,
                DxbcComponentType.SInt32 => ctx.TIvec4,
                _ => ctx.TVec4
            };
            uint ptrIn = ctx.GetPointerType(SpirVStorageClass.Input, vecType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrIn, varId, SpirVStorageClass.Input);
            ctx.Decorate(varId, SpirVDecoration.Location, elem.Register);

            DxbcInterpolationMode interp = declByReg.TryGetValue(elem.Register, out var d)
                ? d.Interpolation
                : DxbcInterpolationMode.Linear;
            if (interp == DxbcInterpolationMode.Constant || elem.ComponentType is DxbcComponentType.UInt32 or DxbcComponentType.SInt32)
            {
                ctx.Decorate(varId, SpirVDecoration.Flat);
            }
            else
            {
                if (interp is DxbcInterpolationMode.LinearNoPerspective or DxbcInterpolationMode.LinearNoPerspectiveCentroid or DxbcInterpolationMode.LinearNoPerspectiveSample)
                {
                    ctx.Decorate(varId, SpirVDecoration.NoPerspective);
                }
                if (interp is DxbcInterpolationMode.LinearCentroid or DxbcInterpolationMode.LinearNoPerspectiveCentroid)
                {
                    ctx.Decorate(varId, SpirVDecoration.Centroid);
                }
                if (interp is DxbcInterpolationMode.LinearSample or DxbcInterpolationMode.LinearNoPerspectiveSample)
                {
                    if (!ctx.Profile.SupportsSampleRateShading)
                    {
                        throw SpirVTranslationDiagnostics.CapabilityRequired(
                            ctx.StageName,
                            "sampleRateShading",
                            "Vulkan device does not support sampleRateShading required by per-sample interpolation.");
                    }
                    ctx.AddCapability(SpirVCapability.SampleRateShading);
                    ctx.Decorate(varId, SpirVDecoration.Sample);
                }
            }
            ctx.InterfaceVars.Add(varId);
            ctx.InputRegs[elem.Register] = new DxbcSpirVInputRegInfo(elem.Register, varId, elem.ComponentType);
        }

        ctx.FallbackMdi?.DeclarePixelInputIo(ctx);

        // Fragment outputs (SV_Target0..N, SV_Depth)
        var seenOut = new HashSet<uint>();
        foreach (var elem in ctx.Program.Outputs)
        {
            if (elem.SystemValue is DxbcSystemValue.Depth or DxbcSystemValue.DepthGreaterEqual or DxbcSystemValue.DepthLessEqual ||
                elem.SemanticName.StartsWith("SV_Depth", StringComparison.OrdinalIgnoreCase))
            {
                EnsurePsDepthVar(ctx);
                continue;
            }
            if (elem.SystemValue == DxbcSystemValue.Coverage || elem.SemanticName.Equals("SV_Coverage", StringComparison.OrdinalIgnoreCase))
            {
                EnsurePsCoverageOutVar(ctx);
                continue;
            }
            if (!seenOut.Add(elem.Register))
            {
                continue;
            }
            uint vecType = elem.ComponentType switch
            {
                DxbcComponentType.UInt32 => ctx.TUvec4,
                DxbcComponentType.SInt32 => ctx.TIvec4,
                _ => ctx.TVec4
            };
            uint ptrOut = ctx.GetPointerType(SpirVStorageClass.Output, vecType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrOut, varId, SpirVStorageClass.Output);
            ctx.Decorate(varId, SpirVDecoration.Location, elem.Register);
            ctx.InterfaceVars.Add(varId);
            uint shadow = ctx.AllocShadowVec4();
            ctx.OutputRegs[elem.Register] = new DxbcSpirVOutputRegInfo(elem.Register, varId, shadow, elem.ComponentType);
        }

        // Ensure depth variable if instructions reference oDepth
        foreach (var inst in ctx.Program.Instructions)
        {
            foreach (var op in inst.Operands)
            {
                if (op.Type is DxbcOperandType.OutputDepth or DxbcOperandType.OutputDepthGreaterEqual or DxbcOperandType.OutputDepthLessEqual)
                {
                    EnsurePsDepthVar(ctx);
                }
                else if (op.Type == DxbcOperandType.OutputCoverageMask)
                {
                    EnsurePsCoverageOutVar(ctx);
                }
                else if (op.Type == DxbcOperandType.InputCoverageMask && ctx.PsCoverageInVar == 0)
                {
                    uint arr = ctx.GetArrayType(ctx.TUint, 1u);
                    ctx.PsCoverageInVar = DeclareBuiltInInput(ctx, arr, SpirVBuiltIn.SampleMask);
                }
            }
        }
    }

    private static void EnsurePsCoverageOutVar(DxbcSpirVTranslationContext ctx)
    {
        if (ctx.PsCoverageOutVar != 0) return;
        uint arr = ctx.GetArrayType(ctx.TUint, 1u);
        uint ptrOut = ctx.GetPointerType(SpirVStorageClass.Output, arr);
        ctx.PsCoverageOutVar = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrOut, ctx.PsCoverageOutVar, SpirVStorageClass.Output);
        ctx.Decorate(ctx.PsCoverageOutVar, SpirVDecoration.BuiltIn, SpirVBuiltIn.SampleMask);
        ctx.InterfaceVars.Add(ctx.PsCoverageOutVar);
        ctx.PsCoverageOutShadowVar = ctx.AllocShadowVec4();
    }

    private static void EnsurePsDepthVar(DxbcSpirVTranslationContext ctx)
    {
        if (ctx.PsDepthVar != 0) return;
        uint ptrOutFloat = ctx.GetPointerType(SpirVStorageClass.Output, ctx.TFloat);
        ctx.PsDepthVar = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrOutFloat, ctx.PsDepthVar, SpirVStorageClass.Output);
        ctx.Decorate(ctx.PsDepthVar, SpirVDecoration.BuiltIn, SpirVBuiltIn.FragDepth);
        ctx.InterfaceVars.Add(ctx.PsDepthVar);
    }

    private static void DeclareComputeIo(DxbcSpirVTranslationContext ctx)
    {
        foreach (var inst in ctx.Program.Instructions)
        {
            foreach (var op in inst.Operands)
            {
                switch (op.Type)
                {
                    case DxbcOperandType.InputThreadId when ctx.CsGlobalIdVar == 0:
                        ctx.CsGlobalIdVar = DeclareBuiltInInput(ctx, ctx.TUvec3, SpirVBuiltIn.GlobalInvocationId);
                        break;
                    case DxbcOperandType.InputThreadGroupId when ctx.CsWorkgroupIdVar == 0:
                        ctx.CsWorkgroupIdVar = DeclareBuiltInInput(ctx, ctx.TUvec3, SpirVBuiltIn.WorkgroupId);
                        break;
                    case DxbcOperandType.InputThreadIdInGroup when ctx.CsLocalIdVar == 0:
                        ctx.CsLocalIdVar = DeclareBuiltInInput(ctx, ctx.TUvec3, SpirVBuiltIn.LocalInvocationId);
                        break;
                    case DxbcOperandType.InputThreadIdInGroupFlattened when ctx.CsLocalIndexVar == 0:
                        ctx.CsLocalIndexVar = DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.LocalInvocationIndex);
                        break;
                }
            }
        }
    }

    private static uint _codecExtract(DxbcSpirVTranslationContext ctx, uint vec4Id, uint comp)
    {
        uint id = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.CompositeExtract, ctx.TFloat, id, vec4Id, comp);
        return id;
    }

    private static uint FirstMaskComponent(byte mask)
    {
        for (uint c = 0; c < 4; c++)
        {
            if ((mask & (1 << (int)c)) != 0) return c;
        }
        return 0u;
    }
}
