using System;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Routes all supported <c>dx.op.*</c> intrinsic calls to the appropriate stage I/O, scalar math,
/// texture, buffer, or compute/wave lowering collaborator, failing closed on any unknown intrinsic
/// or non-DXIL call.
/// </summary>
internal sealed class DxilIntrinsicDispatcher
{
    private readonly DxilTranslationContext _ctx;
    private readonly DxilStageIoEmitter _stageIo;
    private readonly DxilInstructionLowering _instructionLowering;
    private readonly DxilTextureOperations _textureOps;
    private readonly DxilBufferAndMemoryOperations _bufferOps;
    private readonly DxilComputeAndWaveOperations _computeOps;

    internal DxilIntrinsicDispatcher(
        DxilTranslationContext ctx,
        DxilStageIoEmitter stageIo,
        DxilInstructionLowering instructionLowering,
        DxilTextureOperations textureOps,
        DxilBufferAndMemoryOperations bufferOps,
        DxilComputeAndWaveOperations computeOps)
    {
        _ctx = ctx;
        _stageIo = stageIo;
        _instructionLowering = instructionLowering;
        _textureOps = textureOps;
        _bufferOps = bufferOps;
        _computeOps = computeOps;
    }

    internal SpvVal? EmitDxilCall(LlvmInstruction inst)
    {
        string callee = _ctx.GetCalleeName(inst);
        if (!callee.StartsWith("dx.op.", StringComparison.Ordinal))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "NonDxilFunctionCall",
                $"Unsupported DXIL call target '{callee}'.");
        }

        int dxOp = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 0));
        var retTy = _ctx.Module.GetType(inst.TypeId);

        switch (dxOp)
        {
            case 57:  // CreateHandle (tracked in PreScan)
            case 216: // AnnotateHandle (tracked in PreScan)
            case 217: // CreateHandleFromBinding (tracked in PreScan)
            case 218: // CreateHandleFromHeap (tracked in PreScan)
                return null;

            // SM 6.0+ Subgroup / Wave / Quad intrinsics (110..123)
            case >= 110 and <= 123:
                return _computeOps.EmitWaveIntrinsic(inst, dxOp);

            // Stage I/O (4, 5)
            case 4:
                return _stageIo.EmitLoadInput(inst, retTy);
            case 5:
                _stageIo.EmitStoreOutput(inst);
                return null;

            // Constant buffer loads (58, 59)
            case 58:
                return _bufferOps.EmitCBufferLoad(inst, retTy);
            case 59:
                return _bufferOps.EmitCBufferLoadLegacy(inst, retTy);

            // Texture sampling, loads, stores, and gathers (60..67, 73, 74)
            case >= 60 and <= 65:
                return _textureOps.EmitTextureSample(inst, dxOp, retTy);
            case 66:
                return _textureOps.EmitTextureLoad(inst, retTy);
            case 67:
                _textureOps.EmitTextureStore(inst);
                return null;
            case 73:
            case 74:
                return _textureOps.EmitTextureGather(inst, isCmp: dxOp == 74, retTy);

            // Buffer loads and stores (68, 69, 139, 140)
            case 68:
                return _bufferOps.EmitBufferLoad(inst, isRaw: false, retTy);
            case 69:
                _bufferOps.EmitBufferStore(inst, isRaw: false);
                return null;
            case 139:
                return _bufferOps.EmitBufferLoad(inst, isRaw: true, retTy);
            case 140:
                _bufferOps.EmitBufferStore(inst, isRaw: true);
                return null;

            // Resource dimension query (72)
            case 72:
            {
                int handleId = _ctx.RequireOperand(inst, 1);
                if (!_ctx.Handles.TryGetValue(handleId, out var h))
                {
                    throw SpirVTranslationDiagnostics.InvalidBytecode(
                        _ctx.StageName,
                        $"DXIL getDimensions references unresolved handle %{handleId}.");
                }
                return _bufferOps.TryEmitBufferGetDimensions(inst, h, out var bufDims)
                    ? bufDims
                    : _textureOps.EmitTextureGetDimensions(inst, h);
            }

            // Atomics and synchronization (78, 79, 80)
            case 78:
                return _computeOps.EmitAtomicBinOp(inst);
            case 79:
                return _computeOps.EmitAtomicCompareExchange(inst);
            case 80:
                _computeOps.EmitBarrier(inst);
                return null;

            // Pixel discard and screen-space derivatives (82..86)
            case 82:
                _stageIo.EmitDiscard(inst);
                return null;
            case 83:
                return _textureOps.EmitDeriv(SpirVOp.DPdxCoarse, _ctx.RequireOperand(inst, 1));
            case 84:
                return _textureOps.EmitDeriv(SpirVOp.DPdyCoarse, _ctx.RequireOperand(inst, 1));
            case 85:
                return _textureOps.EmitDeriv(SpirVOp.DPdxFine, _ctx.RequireOperand(inst, 1));
            case 86:
                return _textureOps.EmitDeriv(SpirVOp.DPdyFine, _ctx.RequireOperand(inst, 1));

            // Compute thread/group IDs (93..96)
            case 93:
                return _computeOps.EmitComputeBuiltInVec3(_ctx.CsGlobalIdVar, _ctx.RequireOperand(inst, 1));
            case 94:
                return _computeOps.EmitComputeBuiltInVec3(_ctx.CsWorkgroupIdVar, _ctx.RequireOperand(inst, 1));
            case 95:
                return _computeOps.EmitComputeBuiltInVec3(_ctx.CsLocalIdVar, _ctx.RequireOperand(inst, 1));
            case 96:
                return _computeOps.EmitComputeLocalIndex();

            default:
                if (_instructionLowering.TryEmitMathOrBitfieldIntrinsic(inst, dxOp, out var scalarResult))
                {
                    return scalarResult;
                }
                throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                    _ctx.StageName,
                    "DXIL",
                    $"'{callee}' (opcode {dxOp})");
        }
    }
}
