using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Declares Vertex, Pixel, and Compute stage I/O variables, BuiltIns, <c>gl_PerVertex</c>,
/// interpolation decorations, execution modes, output shadow flushes, <c>dx.op.loadInput</c>,
/// <c>dx.op.storeOutput</c>, and pixel <c>dx.op.discard</c>.
/// </summary>
internal sealed class DxilStageIoEmitter
{
    private readonly DxilTranslationContext _ctx;
    private readonly DxilTypeResolver _types;

    internal DxilStageIoEmitter(DxilTranslationContext ctx, DxilTypeResolver types)
    {
        _ctx = ctx;
        _types = types;
    }

    internal void DeclareStageIo()
    {
        switch (_ctx.Reflection.Stage)
        {
            case DxbcShaderStage.Vertex:
                DeclareVertexIo();
                break;
            case DxbcShaderStage.Pixel:
                DeclarePixelIo();
                break;
            case DxbcShaderStage.Compute:
                DeclareComputeIo();
                break;
        }
    }

    internal void EmitExecutionModes(uint mainFn)
    {
        if (_ctx.Reflection.Stage == DxbcShaderStage.Pixel)
        {
            _ctx.Builder.EmitExecutionMode(mainFn, SpirVExecutionMode.OriginUpperLeft);
            if (_ctx.PsDepthVar != 0)
            {
                _ctx.Builder.EmitExecutionMode(mainFn, SpirVExecutionMode.DepthReplacing);
                if (_ctx.PsDepthMode is SpirVExecutionMode.DepthGreater or SpirVExecutionMode.DepthLess)
                {
                    _ctx.Builder.EmitExecutionMode(mainFn, _ctx.PsDepthMode);
                }
            }
        }
        else if (_ctx.Reflection.Stage == DxbcShaderStage.Compute)
        {
            _ctx.Builder.EmitExecutionMode(
                mainFn,
                SpirVExecutionMode.LocalSize,
                Math.Max(1u, _ctx.Reflection.ThreadsX),
                Math.Max(1u, _ctx.Reflection.ThreadsY),
                Math.Max(1u, _ctx.Reflection.ThreadsZ));
        }
    }

    internal void EmitFlushOutputs()
    {
        var flushedGlobals = new HashSet<uint>();
        foreach (var info in _ctx.OutputSigs.Values)
        {
            if (info.IsBuiltIn && info.BuiltInKind == SpirVBuiltIn.Position)
            {
                if (!flushedGlobals.Add(_ctx.VsPerVertexVar)) continue;
                uint posVal = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TVec4, posVal, _ctx.VsPosShadowVar);
                uint ptrPos = _ctx.AllocId();
                SpirVModuleBuilder.Emit(
                    _ctx.FuncBody,
                    SpirVOp.AccessChain,
                    _ctx.GetPointerType(SpirVStorageClass.Output, _ctx.TVec4),
                    ptrPos,
                    _ctx.VsPerVertexVar,
                    _ctx.CInt0);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, ptrPos, posVal);
                continue;
            }
            if (info.IsBuiltIn && info.BuiltInKind is SpirVBuiltIn.Layer or SpirVBuiltIn.ViewportIndex)
            {
                uint globalVar = info.RowGlobalVarIds[0];
                if (!flushedGlobals.Add(globalVar)) continue;
                uint val = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TInt, val, info.RowShadowVarIds[0]);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, globalVar, val);
                continue;
            }
            if (info.IsBuiltIn && info.BuiltInKind == SpirVBuiltIn.FragDepth)
            {
                uint globalVar = info.RowGlobalVarIds[0];
                if (!flushedGlobals.Add(globalVar)) continue;
                uint val = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TFloat, val, info.RowShadowVarIds[0]);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, globalVar, val);
                continue;
            }
            uint vecType = _types.Vec4ForComp(info.CompSpvType);
            for (int r = 0; r < info.RowGlobalVarIds.Length; r++)
            {
                uint globalVar = info.RowGlobalVarIds[r];
                if (!flushedGlobals.Add(globalVar)) continue;
                uint outVal = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, vecType, outVal, info.RowShadowVarIds[r]);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, globalVar, outVal);
            }
        }
    }

    internal SpvVal EmitLoadInput(LlvmInstruction inst, LlvmType retTy)
    {
        int sigId = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 1));
        int colIdx = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 3));
        if (!_ctx.InputSigs.TryGetValue(sigId, out var sig))
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL loadInput references unknown input signature ID {sigId}.");
        }
        if (!_ctx.TryGetConstantInt32(_ctx.RequireOperand(inst, 2), out int rowIdx))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "DynamicSignatureRowIndex",
                $"Dynamic non-constant signature rowIndex in DXIL loadInput for '{sig.Elem.SemanticName}' is not supported.");
        }
        if ((uint)rowIdx >= (uint)sig.RowVarIds.Length)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "SignatureRowIndexBounds",
                $"DXIL loadInput rowIndex {rowIdx} is out of bounds [0..{sig.RowVarIds.Length}) for '{sig.Elem.SemanticName}'.");
        }
        int channelIdx = sig.Elem.StartCol + colIdx;
        if (colIdx < 0 || channelIdx < 0 || channelIdx > 3)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL loadInput column index {colIdx} (startCol {sig.Elem.StartCol}) out of bounds for '{sig.Elem.SemanticName}'.");
        }

        uint rowVarId = sig.RowVarIds[rowIdx];
        if (sig.IsBuiltIn)
        {
            if (sig.BuiltInKind is SpirVBuiltIn.VertexIndex or SpirVBuiltIn.InstanceIndex)
            {
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUint, r, rowVarId);
                return new SpvVal(r, SpvScalarKind.Uint, 32);
            }
            if (sig.BuiltInKind is SpirVBuiltIn.SampleId or SpirVBuiltIn.PrimitiveId)
            {
                uint s = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TInt, s, rowVarId);
                return new SpvVal(_ctx.BitcastToUint(s), SpvScalarKind.Uint, 32);
            }
            if (sig.BuiltInKind == SpirVBuiltIn.FrontFacing)
            {
                uint b = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TBool, b, rowVarId);
                if (retTy.Kind == LlvmTypeKind.Integer && retTy.BitWidth == 1)
                {
                    return new SpvVal(b, SpvScalarKind.Bool, 1);
                }
                uint u = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TUint, u, b, _ctx.CUint1, _ctx.CUint0);
                return new SpvVal(u, SpvScalarKind.Uint, 32);
            }
            if (sig.BuiltInKind == SpirVBuiltIn.FragCoord)
            {
                uint v4 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TVec4, v4, rowVarId);
                uint comp = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TFloat, comp, v4, (uint)channelIdx);
                return new SpvVal(comp, SpvScalarKind.Float, 32);
            }
        }

        uint vecType = _types.Vec4ForComp(sig.CompSpvType);
        uint loadedVec = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, vecType, loadedVec, rowVarId);
        uint scalar = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, sig.CompSpvType, scalar, loadedVec, (uint)channelIdx);

        if (sig.CompSpvType == _ctx.TInt) scalar = _ctx.BitcastToUint(scalar);
        if (retTy.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half)
        {
            if (sig.CompSpvType != _ctx.TFloat)
            {
                uint bf = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, _ctx.TFloat, bf, scalar);
                scalar = bf;
            }
            return new SpvVal(scalar, SpvScalarKind.Float, 32);
        }
        if (sig.CompSpvType == _ctx.TFloat)
        {
            uint bu = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, _ctx.TUint, bu, scalar);
            scalar = bu;
        }
        return new SpvVal(scalar, SpvScalarKind.Uint, retTy.BitWidth > 0 ? retTy.BitWidth : 32);
    }

    internal void EmitStoreOutput(LlvmInstruction inst)
    {
        int sigId = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 1));
        int colIdx = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 3));
        var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 4));
        if (!_ctx.OutputSigs.TryGetValue(sigId, out var sig))
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL storeOutput references unknown output signature ID {sigId}.");
        }
        if (!_ctx.TryGetConstantInt32(_ctx.RequireOperand(inst, 2), out int rowIdx))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "DynamicSignatureRowIndex",
                $"Dynamic non-constant signature rowIndex in DXIL storeOutput for '{sig.Elem.SemanticName}' is not supported.");
        }
        if ((uint)rowIdx >= (uint)sig.RowShadowVarIds.Length)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "SignatureRowIndexBounds",
                $"DXIL storeOutput rowIndex {rowIdx} is out of bounds [0..{sig.RowShadowVarIds.Length}) for '{sig.Elem.SemanticName}'.");
        }
        int channel = sig.Elem.StartCol + colIdx;
        if (colIdx < 0 || channel < 0 || channel > 3)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL storeOutput column index {colIdx} (startCol {sig.Elem.StartCol}) out of bounds for '{sig.Elem.SemanticName}'.");
        }

        uint shadowVarId = sig.RowShadowVarIds[rowIdx];
        if (sig.IsBuiltIn && sig.BuiltInKind is SpirVBuiltIn.Layer or SpirVBuiltIn.ViewportIndex)
        {
            uint s = _ctx.BitcastToInt(_ctx.CoerceScalar(val, SpvScalarKind.Uint));
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, shadowVarId, s);
            return;
        }
        if (sig.IsBuiltIn && sig.BuiltInKind == SpirVBuiltIn.FragDepth)
        {
            uint f = _ctx.CoerceScalar(val, SpvScalarKind.Float);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, shadowVarId, f);
            return;
        }

        uint elemPtrType = _ctx.GetPointerType(SpirVStorageClass.Function, sig.CompSpvType);
        uint compPtr = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, elemPtrType, compPtr, shadowVarId, _ctx.ConstS32(channel));

        uint toStore;
        if (sig.CompSpvType == _ctx.TFloat)
        {
            toStore = val.ScalarKind == SpvScalarKind.Float ? val.Id : _ctx.BitcastToFloat(_ctx.CoerceScalar(val, SpvScalarKind.Uint));
        }
        else if (sig.CompSpvType == _ctx.TInt)
        {
            toStore = _ctx.BitcastToInt(val.ScalarKind == SpvScalarKind.Float ? _ctx.BitcastToUint(val.Id) : _ctx.CoerceScalar(val, SpvScalarKind.Uint));
        }
        else
        {
            toStore = val.ScalarKind == SpvScalarKind.Float ? _ctx.BitcastToUint(val.Id) : _ctx.CoerceScalar(val, SpvScalarKind.Uint);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, compPtr, toStore);
    }

    internal void EmitDiscard(LlvmInstruction inst)
    {
        if (_ctx.Reflection.Stage != DxbcShaderStage.Pixel)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "DiscardStage",
                "DXIL discard is only valid in Pixel shaders.");
        }
        uint cond = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Bool);
        uint lKill = _ctx.AllocId();
        uint lAfter = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, lAfter, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, lKill, lAfter);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lKill);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Kill);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lAfter);
    }

    private int ComputeSignatureLocation(int startRow, int rowOffset)
    {
        long loc = (long)Math.Max(0, startRow) + rowOffset;
        if (loc < 0 || loc > int.MaxValue)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL signature location {loc} overflows Int32.");
        }
        return (int)loc;
    }

    private void DeclareVertexIo()
    {
        var locVars = new Dictionary<int, (uint VarId, uint CompType)>();
        foreach (var elem in _ctx.Reflection.Inputs)
        {
            if (elem.SemanticKind == DxilSemanticKind.VertexID || elem.SemanticName.Equals("SV_VertexID", StringComparison.OrdinalIgnoreCase))
            {
                if (_ctx.VsVertexIndexVar == 0) _ctx.VsVertexIndexVar = _ctx.DeclareBuiltInInput(_ctx.TUint, SpirVBuiltIn.VertexIndex);
                _ctx.InputSigs[elem.Id] = new InputSigInfo(elem, [_ctx.VsVertexIndexVar], _ctx.TUint, true, SpirVBuiltIn.VertexIndex);
                continue;
            }
            if (elem.SemanticKind == DxilSemanticKind.InstanceID || elem.SemanticName.Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase))
            {
                if (_ctx.VsInstanceIndexVar == 0) _ctx.VsInstanceIndexVar = _ctx.DeclareBuiltInInput(_ctx.TUint, SpirVBuiltIn.InstanceIndex);
                _ctx.InputSigs[elem.Id] = new InputSigInfo(elem, [_ctx.VsInstanceIndexVar], _ctx.TUint, true, SpirVBuiltIn.InstanceIndex);
                continue;
            }
            int rows = Math.Max(1, elem.Rows);
            uint compType = _types.MapComponentSpvType(elem.ComponentType);
            var rowVars = new uint[rows];
            for (int r = 0; r < rows; r++)
            {
                int loc = ComputeSignatureLocation(elem.StartRow, r);
                if (!locVars.TryGetValue(loc, out var existing))
                {
                    uint vecType = _types.Vec4ForComp(compType);
                    uint ptrIn = _ctx.GetPointerType(SpirVStorageClass.Input, vecType);
                    uint varId = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrIn, varId, SpirVStorageClass.Input);
                    int semIdx = elem.SemanticIndices.Length > r
                        ? elem.SemanticIndices[r]
                        : (elem.SemanticIndices.Length > 0 ? elem.SemanticIndices[0] + r : r);
                    _ctx.EmitName(varId, $"in_{elem.SemanticName}{semIdx}");
                    _ctx.Decorate(varId, SpirVDecoration.Location, (uint)loc);
                    _ctx.InterfaceVars.Add(varId);
                    existing = (varId, compType);
                    locVars[loc] = existing;
                }
                rowVars[r] = existing.VarId;
                compType = existing.CompType;
            }
            _ctx.InputSigs[elem.Id] = new InputSigInfo(elem, rowVars, compType, false, 0u);
        }

        // gl_PerVertex for SV_Position
        uint perVertStruct = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeStruct, perVertStruct, _ctx.TVec4);
        _ctx.Decorate(perVertStruct, SpirVDecoration.Block);
        _ctx.MemberDecorate(perVertStruct, 0u, SpirVDecoration.BuiltIn, SpirVBuiltIn.Position);
        uint ptrPerVert = _ctx.GetPointerType(SpirVStorageClass.Output, perVertStruct);
        _ctx.VsPerVertexVar = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrPerVert, _ctx.VsPerVertexVar, SpirVStorageClass.Output);
        _ctx.InterfaceVars.Add(_ctx.VsPerVertexVar);
        _ctx.VsPosShadowVar = _ctx.AllocFuncVar(_ctx.TVec4, _ctx.CVec4PosInit);

        var outLocVars = new Dictionary<int, (uint GlobalId, uint ShadowId, uint CompType)>();
        foreach (var elem in _ctx.Reflection.Outputs)
        {
            if (elem.SemanticKind == DxilSemanticKind.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
            {
                _ctx.OutputSigs[elem.Id] = new OutputSigInfo(elem, [_ctx.VsPerVertexVar], [_ctx.VsPosShadowVar], _ctx.TFloat, true, SpirVBuiltIn.Position);
                continue;
            }
            if (elem.SemanticKind == DxilSemanticKind.RenderTargetArrayIndex || elem.SemanticName.Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase))
            {
                if (_ctx.OutLayerVar == 0)
                {
                    if (!_ctx.Profile.SupportsShaderOutputLayer)
                    {
                        throw SpirVTranslationDiagnostics.CapabilityRequired(
                            _ctx.StageName,
                            "shaderOutputLayer",
                            "Vulkan device does not support vertex shader SV_RenderTargetArrayIndex (shaderOutputLayer / VK_EXT_shader_viewport_index_layer).");
                    }
                    if (_ctx.Profile.MaxSpirVVersion >= SpirVConstants.Version15)
                    {
                        _ctx.RequireSpirVVersion(SpirVConstants.Version15);
                        _ctx.AddCapability(SpirVCapability.ShaderLayer);
                    }
                    else
                    {
                        _ctx.AddExtension(SpirVConstants.ExtShaderViewportIndexLayer);
                        _ctx.AddCapability(SpirVCapability.ShaderViewportIndexLayerEXT);
                    }
                    _ctx.OutLayerVar = _ctx.DeclareBuiltInOutput(_ctx.TInt, SpirVBuiltIn.Layer);
                    _ctx.OutLayerShadowVar = _ctx.AllocFuncVar(_ctx.TInt, _ctx.CInt0);
                }
                _ctx.OutputSigs[elem.Id] = new OutputSigInfo(elem, [_ctx.OutLayerVar], [_ctx.OutLayerShadowVar], _ctx.TInt, true, SpirVBuiltIn.Layer);
                continue;
            }
            if (elem.SemanticKind == DxilSemanticKind.ViewportArrayIndex || elem.SemanticName.Equals("SV_ViewportArrayIndex", StringComparison.OrdinalIgnoreCase))
            {
                if (_ctx.OutViewportVar == 0)
                {
                    if (!_ctx.Profile.SupportsShaderOutputLayer)
                    {
                        throw SpirVTranslationDiagnostics.CapabilityRequired(
                            _ctx.StageName,
                            "shaderOutputViewportIndex",
                            "Vulkan device does not support vertex shader SV_ViewportArrayIndex (shaderOutputViewportIndex / VK_EXT_shader_viewport_index_layer).");
                    }
                    if (_ctx.Profile.MaxSpirVVersion >= SpirVConstants.Version15)
                    {
                        _ctx.RequireSpirVVersion(SpirVConstants.Version15);
                        _ctx.AddCapability(SpirVCapability.ShaderViewportIndex);
                    }
                    else
                    {
                        _ctx.AddExtension(SpirVConstants.ExtShaderViewportIndexLayer);
                        _ctx.AddCapability(SpirVCapability.ShaderViewportIndexLayerEXT);
                    }
                    _ctx.OutViewportVar = _ctx.DeclareBuiltInOutput(_ctx.TInt, SpirVBuiltIn.ViewportIndex);
                    _ctx.OutViewportShadowVar = _ctx.AllocFuncVar(_ctx.TInt, _ctx.CInt0);
                }
                _ctx.OutputSigs[elem.Id] = new OutputSigInfo(elem, [_ctx.OutViewportVar], [_ctx.OutViewportShadowVar], _ctx.TInt, true, SpirVBuiltIn.ViewportIndex);
                continue;
            }

            int rows = Math.Max(1, elem.Rows);
            uint compType = _types.MapComponentSpvType(elem.ComponentType);
            var rowGlobals = new uint[rows];
            var rowShadows = new uint[rows];
            for (int r = 0; r < rows; r++)
            {
                int loc = ComputeSignatureLocation(elem.StartRow, r);
                if (!outLocVars.TryGetValue(loc, out var existing))
                {
                    uint vecType = _types.Vec4ForComp(compType);
                    uint ptrOut = _ctx.GetPointerType(SpirVStorageClass.Output, vecType);
                    uint globalVar = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrOut, globalVar, SpirVStorageClass.Output);
                    _ctx.Decorate(globalVar, SpirVDecoration.Location, (uint)loc);
                    if (compType != _ctx.TFloat) _ctx.Decorate(globalVar, SpirVDecoration.Flat);
                    _ctx.InterfaceVars.Add(globalVar);
                    uint shadowVar = _ctx.AllocFuncVar(vecType, _types.ZeroVec4ForComp(compType));
                    existing = (globalVar, shadowVar, compType);
                    outLocVars[loc] = existing;
                }
                rowGlobals[r] = existing.GlobalId;
                rowShadows[r] = existing.ShadowId;
                compType = existing.CompType;
            }
            _ctx.OutputSigs[elem.Id] = new OutputSigInfo(elem, rowGlobals, rowShadows, compType, false, 0u);
        }
    }

    private void DeclarePixelIo()
    {
        var inLocVars = new Dictionary<int, (uint VarId, uint CompType)>();
        foreach (var elem in _ctx.Reflection.Inputs)
        {
            if (elem.SemanticKind == DxilSemanticKind.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
            {
                if (_ctx.PsFragCoordVar == 0) _ctx.PsFragCoordVar = _ctx.DeclareBuiltInInput(_ctx.TVec4, SpirVBuiltIn.FragCoord);
                _ctx.InputSigs[elem.Id] = new InputSigInfo(elem, [_ctx.PsFragCoordVar], _ctx.TFloat, true, SpirVBuiltIn.FragCoord);
                continue;
            }
            if (elem.SemanticKind == DxilSemanticKind.IsFrontFace || elem.SemanticName.Equals("SV_IsFrontFace", StringComparison.OrdinalIgnoreCase))
            {
                if (_ctx.PsFrontFacingVar == 0) _ctx.PsFrontFacingVar = _ctx.DeclareBuiltInInput(_ctx.TBool, SpirVBuiltIn.FrontFacing);
                _ctx.InputSigs[elem.Id] = new InputSigInfo(elem, [_ctx.PsFrontFacingVar], _ctx.TBool, true, SpirVBuiltIn.FrontFacing);
                continue;
            }
            if (elem.SemanticKind == DxilSemanticKind.SampleIndex || elem.SemanticName.Equals("SV_SampleIndex", StringComparison.OrdinalIgnoreCase))
            {
                _ctx.AddCapability(SpirVCapability.SampleRateShading);
                if (_ctx.PsSampleIdVar == 0)
                {
                    _ctx.PsSampleIdVar = _ctx.DeclareBuiltInInput(_ctx.TInt, SpirVBuiltIn.SampleId);
                    _ctx.Decorate(_ctx.PsSampleIdVar, SpirVDecoration.Flat);
                }
                _ctx.InputSigs[elem.Id] = new InputSigInfo(elem, [_ctx.PsSampleIdVar], _ctx.TInt, true, SpirVBuiltIn.SampleId);
                continue;
            }
            if (elem.SemanticKind == DxilSemanticKind.PrimitiveID || elem.SemanticName.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase))
            {
                _ctx.AddCapability(SpirVCapability.Geometry);
                if (_ctx.PsPrimIdVar == 0)
                {
                    _ctx.PsPrimIdVar = _ctx.DeclareBuiltInInput(_ctx.TInt, SpirVBuiltIn.PrimitiveId);
                    _ctx.Decorate(_ctx.PsPrimIdVar, SpirVDecoration.Flat);
                }
                _ctx.InputSigs[elem.Id] = new InputSigInfo(elem, [_ctx.PsPrimIdVar], _ctx.TInt, true, SpirVBuiltIn.PrimitiveId);
                continue;
            }

            int rows = Math.Max(1, elem.Rows);
            uint compType = _types.MapComponentSpvType(elem.ComponentType);
            var rowVars = new uint[rows];
            for (int r = 0; r < rows; r++)
            {
                int loc = ComputeSignatureLocation(elem.StartRow, r);
                if (!inLocVars.TryGetValue(loc, out var existing))
                {
                    uint vecType = _types.Vec4ForComp(compType);
                    uint ptrIn = _ctx.GetPointerType(SpirVStorageClass.Input, vecType);
                    uint varId = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrIn, varId, SpirVStorageClass.Input);
                    _ctx.Decorate(varId, SpirVDecoration.Location, (uint)loc);
                    ApplyInterpolationDecorations(varId, elem.InterpMode, compType);
                    _ctx.InterfaceVars.Add(varId);
                    existing = (varId, compType);
                    inLocVars[loc] = existing;
                }
                rowVars[r] = existing.VarId;
                compType = existing.CompType;
            }
            _ctx.InputSigs[elem.Id] = new InputSigInfo(elem, rowVars, compType, false, 0u);
        }

        var outTargetVars = new Dictionary<int, (uint GlobalId, uint ShadowId, uint CompType)>();
        foreach (var elem in _ctx.Reflection.Outputs)
        {
            if (elem.SemanticKind is DxilSemanticKind.Depth or DxilSemanticKind.DepthLessEqual or DxilSemanticKind.DepthGreaterEqual
                || elem.SemanticName.Equals("SV_Depth", StringComparison.OrdinalIgnoreCase)
                || elem.SemanticName.Equals("SV_DepthLessEqual", StringComparison.OrdinalIgnoreCase)
                || elem.SemanticName.Equals("SV_DepthGreaterEqual", StringComparison.OrdinalIgnoreCase))
            {
                if (_ctx.PsDepthVar == 0)
                {
                    _ctx.PsDepthVar = _ctx.DeclareBuiltInOutput(_ctx.TFloat, SpirVBuiltIn.FragDepth);
                    _ctx.PsDepthShadowVar = _ctx.AllocFuncVar(_ctx.TFloat, _ctx.CFloat0);
                }
                _ctx.PsDepthMode = elem.SemanticKind switch
                {
                    DxilSemanticKind.DepthGreaterEqual => SpirVExecutionMode.DepthGreater,
                    DxilSemanticKind.DepthLessEqual => SpirVExecutionMode.DepthLess,
                    _ => SpirVExecutionMode.DepthReplacing
                };
                _ctx.OutputSigs[elem.Id] = new OutputSigInfo(elem, [_ctx.PsDepthVar], [_ctx.PsDepthShadowVar], _ctx.TFloat, true, SpirVBuiltIn.FragDepth);
                continue;
            }

            int rows = Math.Max(1, elem.Rows);
            uint compType = _types.MapComponentSpvType(elem.ComponentType);
            var rowGlobals = new uint[rows];
            var rowShadows = new uint[rows];
            for (int r = 0; r < rows; r++)
            {
                int targetIdx = elem.SemanticIndices.Length > r
                    ? elem.SemanticIndices[r]
                    : (elem.SemanticIndices.Length > 0
                        ? ComputeSignatureLocation(elem.SemanticIndices[0], r)
                        : ComputeSignatureLocation(elem.StartRow, r));
                if (!outTargetVars.TryGetValue(targetIdx, out var existing))
                {
                    uint vecType = _types.Vec4ForComp(compType);
                    uint ptrOut = _ctx.GetPointerType(SpirVStorageClass.Output, vecType);
                    uint globalVar = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrOut, globalVar, SpirVStorageClass.Output);
                    _ctx.EmitName(globalVar, $"out_SV_Target{targetIdx}");
                    _ctx.Decorate(globalVar, SpirVDecoration.Location, (uint)targetIdx);
                    _ctx.InterfaceVars.Add(globalVar);
                    uint shadowVar = _ctx.AllocFuncVar(vecType, _types.ZeroVec4ForComp(compType));
                    existing = (globalVar, shadowVar, compType);
                    outTargetVars[targetIdx] = existing;
                }
                rowGlobals[r] = existing.GlobalId;
                rowShadows[r] = existing.ShadowId;
                compType = existing.CompType;
            }
            _ctx.OutputSigs[elem.Id] = new OutputSigInfo(elem, rowGlobals, rowShadows, compType, false, 0u);
        }
    }

    private void DeclareComputeIo()
    {
        _ctx.CsGlobalIdVar = _ctx.DeclareBuiltInInput(_ctx.TUvec3, SpirVBuiltIn.GlobalInvocationId);
        _ctx.CsWorkgroupIdVar = _ctx.DeclareBuiltInInput(_ctx.TUvec3, SpirVBuiltIn.WorkgroupId);
        _ctx.CsLocalIdVar = _ctx.DeclareBuiltInInput(_ctx.TUvec3, SpirVBuiltIn.LocalInvocationId);
        _ctx.CsLocalIndexVar = _ctx.DeclareBuiltInInput(_ctx.TUint, SpirVBuiltIn.LocalInvocationIndex);
    }

    private void ApplyInterpolationDecorations(uint varId, DxilInterpolationMode mode, uint compType)
    {
        if (compType != _ctx.TFloat || mode == DxilInterpolationMode.Constant)
        {
            _ctx.Decorate(varId, SpirVDecoration.Flat);
            return;
        }
        switch (mode)
        {
            case DxilInterpolationMode.LinearCentroid:
                _ctx.Decorate(varId, SpirVDecoration.Centroid);
                break;
            case DxilInterpolationMode.LinearNoperspective:
                _ctx.Decorate(varId, SpirVDecoration.NoPerspective);
                break;
            case DxilInterpolationMode.LinearNoperspectiveCentroid:
                _ctx.Decorate(varId, SpirVDecoration.NoPerspective);
                _ctx.Decorate(varId, SpirVDecoration.Centroid);
                break;
            case DxilInterpolationMode.LinearSample:
                _ctx.AddCapability(SpirVCapability.SampleRateShading);
                _ctx.Decorate(varId, SpirVDecoration.Sample);
                break;
            case DxilInterpolationMode.LinearNoperspectiveSample:
                _ctx.AddCapability(SpirVCapability.SampleRateShading);
                _ctx.Decorate(varId, SpirVDecoration.NoPerspective);
                _ctx.Decorate(varId, SpirVDecoration.Sample);
                break;
        }
    }
}
