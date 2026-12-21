using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Orchestrates the modular DXBC-to-SPIR-V translation pipeline and dispatches
/// all 151 executable/structural DXBC SM4/SM5 opcodes to their dedicated emitters.
/// Fails closed on unsupported opcodes (dynamic class linkage and FP64 double ops).
/// </summary>
internal sealed class DxbcSpirVInstructionDispatcher
{
    private readonly DxbcSpirVTranslationContext _ctx;
    private readonly DxbcSpirVControlFlowEmitter _controlFlow;
    private readonly DxbcSpirVAluEmitter _alu;
    private readonly DxbcSpirVTextureEmitter _texture;
    private readonly DxbcSpirVBufferEmitter _buffer;
    private readonly DxbcSpirVComputeEmitter _compute;

    private DxbcSpirVInstructionDispatcher(DxbcSpirVTranslationContext ctx)
    {
        _ctx = ctx;
        var codec = new DxbcSpirVOperandCodec(ctx);
        _controlFlow = new DxbcSpirVControlFlowEmitter(ctx, codec);
        _alu = new DxbcSpirVAluEmitter(ctx, codec);
        _texture = new DxbcSpirVTextureEmitter(ctx, codec);
        _buffer = new DxbcSpirVBufferEmitter(ctx, codec);
        _compute = new DxbcSpirVComputeEmitter(ctx, codec, _buffer);
    }

    internal static byte[] Translate(
        DxbcProgram program,
        VulkanShaderTargetProfile profile,
        DxbcSpirVFallbackMdiStrategy? fallbackMdi = null)
    {
        var ctx = new DxbcSpirVTranslationContext(program, profile, fallbackMdi);
        var dispatcher = new DxbcSpirVInstructionDispatcher(ctx);
        return dispatcher.Build();
    }

    private byte[] Build()
    {
        _ctx.AddCapability(SpirVCapability.Shader);
        _ctx.GlslExtId = _ctx.Builder.EmitExtInstImport(SpirVConstants.GlslStd450Name);
        _ctx.Builder.EmitMemoryModel(SpirVAddressingModel.Logical, SpirVMemoryModel.Glsl450);

        _ctx.InitCoreTypes();
        DxbcSpirVUsageAnalyzer.Analyze(_ctx);
        DxbcSpirVResourceBinder.DeclareResources(_ctx);
        DxbcSpirVStageIoEmitter.DeclareStageIo(_ctx);
        DxbcSpirVStageIoEmitter.DeclareTempRegisters(_ctx);

        uint tFn = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeFunction, tFn, _ctx.TVoid);
        uint mainFn = _ctx.AllocId();

        _controlFlow.EmitSubroutinesAndMainBody(tFn, EmitInstruction);

        uint execModel = DxbcSpirVStageIoEmitter.GetExecutionModel(_ctx.Program.Stage);
        var entryPointInterfaces = BuildEntryPointInterfaces();
        _ctx.Builder.EmitEntryPoint(execModel, mainFn, "main", entryPointInterfaces);
        DxbcSpirVStageIoEmitter.EmitStageExecutionModes(_ctx, mainFn);

        return _ctx.Builder.BuildBytes(_ctx.TVoid, mainFn, tFn);
    }

    private List<uint> BuildEntryPointInterfaces()
    {
        var seen = new HashSet<uint>();
        var interfaces = new List<uint>(_ctx.InterfaceVars.Count);
        foreach (uint varId in _ctx.InterfaceVars)
        {
            if (seen.Add(varId))
            {
                interfaces.Add(varId);
            }
        }

        if (_ctx.Builder.Version < SpirVConstants.Version14)
        {
            return interfaces;
        }

        var globalVarOrder = new List<uint>();
        var globalVarSet = new HashSet<uint>();
        var types = _ctx.Types;
        int cursor = 0;
        while (cursor < types.Count)
        {
            uint header = types[cursor];
            int len = (int)(header >> 16);
            uint opcode = header & 0xFFFFu;
            if (opcode == SpirVOp.Variable && len >= 4 && types[cursor + 3] != SpirVStorageClass.Function)
            {
                uint varId = types[cursor + 2];
                if (globalVarSet.Add(varId))
                {
                    globalVarOrder.Add(varId);
                }
            }
            cursor += len;
        }

        var usedGlobals = new HashSet<uint>();
        ScanUsedGlobalVariables(_ctx.FuncBody, globalVarSet, usedGlobals);
        ScanUsedGlobalVariables(_ctx.SubroutineWords, globalVarSet, usedGlobals);

        foreach (uint varId in globalVarOrder)
        {
            if (usedGlobals.Contains(varId) && seen.Add(varId))
            {
                interfaces.Add(varId);
            }
        }

        return interfaces;
    }

    private static void ScanUsedGlobalVariables(List<uint> words, HashSet<uint> globalVarSet, HashSet<uint> usedGlobals)
    {
        int cursor = 0;
        while (cursor < words.Count)
        {
            uint header = words[cursor];
            int len = (int)(header >> 16);
            uint opcode = header & 0xFFFFu;
            switch (opcode)
            {
                case SpirVOp.Load:
                case SpirVOp.AccessChain:
                case SpirVOp.InBoundsAccessChain:
                case SpirVOp.PtrAccessChain:
                case SpirVOp.InBoundsPtrAccessChain:
                case SpirVOp.ArrayLength:
                case SpirVOp.ImageTexelPointer:
                case SpirVOp.CopyObject:
                case SpirVOp.AtomicLoad:
                case SpirVOp.AtomicExchange:
                case SpirVOp.AtomicCompareExchange:
                case SpirVOp.AtomicCompareExchangeWeak:
                case SpirVOp.AtomicIIncrement:
                case SpirVOp.AtomicIDecrement:
                case SpirVOp.AtomicIAdd:
                case SpirVOp.AtomicISub:
                case SpirVOp.AtomicSMin:
                case SpirVOp.AtomicUMin:
                case SpirVOp.AtomicSMax:
                case SpirVOp.AtomicUMax:
                case SpirVOp.AtomicAnd:
                case SpirVOp.AtomicOr:
                case SpirVOp.AtomicXor:
                    if (len > 3 && globalVarSet.Contains(words[cursor + 3]))
                    {
                        usedGlobals.Add(words[cursor + 3]);
                    }
                    break;
                case SpirVOp.Store:
                case SpirVOp.AtomicStore:
                case SpirVOp.LifetimeStart:
                case SpirVOp.LifetimeStop:
                    if (len > 1 && globalVarSet.Contains(words[cursor + 1]))
                    {
                        usedGlobals.Add(words[cursor + 1]);
                    }
                    break;
                case SpirVOp.CopyMemory:
                case SpirVOp.CopyMemorySized:
                    if (len > 1 && globalVarSet.Contains(words[cursor + 1])) usedGlobals.Add(words[cursor + 1]);
                    if (len > 2 && globalVarSet.Contains(words[cursor + 2])) usedGlobals.Add(words[cursor + 2]);
                    break;
                case SpirVOp.ExtInst:
                    for (int i = cursor + 5; i < cursor + len; i++)
                    {
                        if (globalVarSet.Contains(words[i])) usedGlobals.Add(words[i]);
                    }
                    break;
                case SpirVOp.FunctionCall:
                    for (int i = cursor + 4; i < cursor + len; i++)
                    {
                        if (globalVarSet.Contains(words[i])) usedGlobals.Add(words[i]);
                    }
                    break;
                case SpirVOp.Select:
                    if (len > 4 && globalVarSet.Contains(words[cursor + 4])) usedGlobals.Add(words[cursor + 4]);
                    if (len > 5 && globalVarSet.Contains(words[cursor + 5])) usedGlobals.Add(words[cursor + 5]);
                    break;
                case SpirVOp.Phi:
                    for (int i = cursor + 3; i < cursor + len; i += 2)
                    {
                        if (globalVarSet.Contains(words[i])) usedGlobals.Add(words[i]);
                    }
                    break;
            }
            cursor += len;
        }
    }

    private void EmitInstruction(DxbcInstruction inst)
    {
        // Structural control flow keywords MUST be processed even when BlockTerminated is true
        switch (inst.Opcode)
        {
            case DxbcOpcode.Else:
                _controlFlow.EmitElse();
                return;
            case DxbcOpcode.EndIf:
                _controlFlow.EmitEndIf();
                return;
            case DxbcOpcode.EndLoop:
                _controlFlow.EmitEndLoop();
                return;
            case DxbcOpcode.Case:
                _controlFlow.EmitSwitchCase(inst);
                return;
            case DxbcOpcode.Default:
                _controlFlow.EmitSwitchDefault();
                return;
            case DxbcOpcode.EndSwitch:
                _controlFlow.EmitEndSwitch();
                return;
        }

        if (_ctx.BlockTerminated)
        {
            return;
        }

        switch (inst.Opcode)
        {
            case DxbcOpcode.Nop:
            case DxbcOpcode.Label:
            case DxbcOpcode.HsDecls:
            case DxbcOpcode.HsControlPointPhase:
            case DxbcOpcode.HsForkPhase:
            case DxbcOpcode.HsJoinPhase:
                return;
            case DxbcOpcode.Call:
                _controlFlow.EmitCall(inst);
                return;
            case DxbcOpcode.CallC:
                _controlFlow.EmitCallC(inst);
                return;
            case DxbcOpcode.Emit:
            case DxbcOpcode.EmitStream:
                _controlFlow.EmitGeometryEmit();
                return;
            case DxbcOpcode.Cut:
            case DxbcOpcode.CutStream:
                _controlFlow.EmitGeometryCut();
                return;
            case DxbcOpcode.EmitThenCut:
            case DxbcOpcode.EmitThenCutStream:
                _controlFlow.EmitGeometryEmitThenCut();
                return;
            case DxbcOpcode.Ret:
                _controlFlow.EmitRet();
                return;
            case DxbcOpcode.RetC:
                _controlFlow.EmitRetC(inst);
                return;
            case DxbcOpcode.Discard:
                _controlFlow.EmitDiscard(inst);
                return;
            case DxbcOpcode.If:
                _controlFlow.EmitIf(inst);
                return;
            case DxbcOpcode.Loop:
                _controlFlow.EmitLoop();
                return;
            case DxbcOpcode.Break:
                _controlFlow.EmitBreak();
                return;
            case DxbcOpcode.BreakC:
                _controlFlow.EmitBreakC(inst);
                return;
            case DxbcOpcode.Continue:
                _controlFlow.EmitContinue();
                return;
            case DxbcOpcode.ContinueC:
                _controlFlow.EmitContinueC(inst);
                return;
            case DxbcOpcode.Switch:
                _controlFlow.EmitSwitch(inst);
                return;
            case DxbcOpcode.Mov:
                _alu.EmitMov(inst);
                return;
            case DxbcOpcode.MovC:
                _alu.EmitMovC(inst);
                return;
            case DxbcOpcode.SwapC:
                _alu.EmitSwapC(inst);
                return;
            case DxbcOpcode.Add:
                _alu.EmitBinaryFloat(inst, SpirVOp.FAdd);
                return;
            case DxbcOpcode.Mul:
                _alu.EmitBinaryFloat(inst, SpirVOp.FMul);
                return;
            case DxbcOpcode.Div:
                _alu.EmitBinaryFloat(inst, SpirVOp.FDiv);
                return;
            case DxbcOpcode.Mad:
                _alu.EmitMad(inst);
                return;
            case DxbcOpcode.Min:
                _alu.EmitGlslBinaryFloat(inst, SpirVGlslStd450Op.FMin);
                return;
            case DxbcOpcode.Max:
                _alu.EmitGlslBinaryFloat(inst, SpirVGlslStd450Op.FMax);
                return;
            case DxbcOpcode.Dp2:
                _alu.EmitDot(inst, 2);
                return;
            case DxbcOpcode.Dp3:
                _alu.EmitDot(inst, 3);
                return;
            case DxbcOpcode.Dp4:
                _alu.EmitDot(inst, 4);
                return;
            case DxbcOpcode.Sqrt:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.Sqrt);
                return;
            case DxbcOpcode.Rsq:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.InverseSqrt);
                return;
            case DxbcOpcode.Rcp:
                _alu.EmitRcp(inst);
                return;
            case DxbcOpcode.Exp:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.Exp2);
                return;
            case DxbcOpcode.Log:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.Log2);
                return;
            case DxbcOpcode.Frc:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.Fract);
                return;
            case DxbcOpcode.RoundNe:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.RoundEven);
                return;
            case DxbcOpcode.RoundNi:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.Floor);
                return;
            case DxbcOpcode.RoundPi:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.Ceil);
                return;
            case DxbcOpcode.RoundZ:
                _alu.EmitGlslUnaryFloat(inst, SpirVGlslStd450Op.Trunc);
                return;
            case DxbcOpcode.SinCos:
                _alu.EmitSinCos(inst);
                return;
            case DxbcOpcode.DerivRtx:
                _alu.EmitUnaryFloatOp(inst, SpirVOp.DPdx);
                return;
            case DxbcOpcode.DerivRty:
                _alu.EmitUnaryFloatOp(inst, SpirVOp.DPdy);
                return;
            case DxbcOpcode.DerivRtxFine:
                _alu.EmitUnaryFloatOp(inst, SpirVOp.DPdxFine);
                return;
            case DxbcOpcode.DerivRtyFine:
                _alu.EmitUnaryFloatOp(inst, SpirVOp.DPdyFine);
                return;
            case DxbcOpcode.DerivRtxCoarse:
                _alu.EmitUnaryFloatOp(inst, SpirVOp.DPdxCoarse);
                return;
            case DxbcOpcode.DerivRtyCoarse:
                _alu.EmitUnaryFloatOp(inst, SpirVOp.DPdyCoarse);
                return;
            case DxbcOpcode.Eq:
                _alu.EmitFloatCompare(inst, SpirVOp.FOrdEqual);
                return;
            case DxbcOpcode.Ne:
                _alu.EmitFloatCompare(inst, SpirVOp.FUnordNotEqual);
                return;
            case DxbcOpcode.Lt:
                _alu.EmitFloatCompare(inst, SpirVOp.FOrdLessThan);
                return;
            case DxbcOpcode.Ge:
                _alu.EmitFloatCompare(inst, SpirVOp.FOrdGreaterThanEqual);
                return;
            case DxbcOpcode.FtoI:
                _alu.EmitConvertFloatToInt(inst, signed: true);
                return;
            case DxbcOpcode.FtoU:
                _alu.EmitConvertFloatToInt(inst, signed: false);
                return;
            case DxbcOpcode.ItoF:
                _alu.EmitConvertIntToFloat(inst, signed: true);
                return;
            case DxbcOpcode.UtoF:
                _alu.EmitConvertIntToFloat(inst, signed: false);
                return;
            case DxbcOpcode.F16toF32:
                _alu.EmitF16ToF32(inst);
                return;
            case DxbcOpcode.F32toF16:
                _alu.EmitF32ToF16(inst);
                return;
            case DxbcOpcode.IAdd:
                _alu.EmitBinaryInt(inst, SpirVOp.IAdd, signed: true);
                return;
            case DxbcOpcode.INeg:
                _alu.EmitUnaryInt(inst, SpirVOp.SNegate, signed: true);
                return;
            case DxbcOpcode.IMin:
                _alu.EmitGlslBinaryInt(inst, SpirVGlslStd450Op.SMin, signed: true);
                return;
            case DxbcOpcode.IMax:
                _alu.EmitGlslBinaryInt(inst, SpirVGlslStd450Op.SMax, signed: true);
                return;
            case DxbcOpcode.UMin:
                _alu.EmitGlslBinaryInt(inst, SpirVGlslStd450Op.UMin, signed: false);
                return;
            case DxbcOpcode.UMax:
                _alu.EmitGlslBinaryInt(inst, SpirVGlslStd450Op.UMax, signed: false);
                return;
            case DxbcOpcode.IMad:
                _alu.EmitIMad(inst, signed: true);
                return;
            case DxbcOpcode.UMad:
                _alu.EmitIMad(inst, signed: false);
                return;
            case DxbcOpcode.IMul:
                _alu.EmitMulExtended(inst, signed: true);
                return;
            case DxbcOpcode.UMul:
                _alu.EmitMulExtended(inst, signed: false);
                return;
            case DxbcOpcode.UDiv:
                _alu.EmitUDiv(inst);
                return;
            case DxbcOpcode.And:
                _alu.EmitBinaryInt(inst, SpirVOp.BitwiseAnd, signed: false);
                return;
            case DxbcOpcode.Or:
                _alu.EmitBinaryInt(inst, SpirVOp.BitwiseOr, signed: false);
                return;
            case DxbcOpcode.Xor:
                _alu.EmitBinaryInt(inst, SpirVOp.BitwiseXor, signed: false);
                return;
            case DxbcOpcode.Not:
                _alu.EmitUnaryInt(inst, SpirVOp.Not, signed: false);
                return;
            case DxbcOpcode.IShl:
                _alu.EmitShift(inst, SpirVOp.ShiftLeftLogical, signed: false);
                return;
            case DxbcOpcode.IShr:
                _alu.EmitShift(inst, SpirVOp.ShiftRightArithmetic, signed: true);
                return;
            case DxbcOpcode.UShr:
                _alu.EmitShift(inst, SpirVOp.ShiftRightLogical, signed: false);
                return;
            case DxbcOpcode.IEq:
                _alu.EmitIntCompare(inst, SpirVOp.IEqual, signed: true);
                return;
            case DxbcOpcode.INe:
                _alu.EmitIntCompare(inst, SpirVOp.INotEqual, signed: true);
                return;
            case DxbcOpcode.ILt:
                _alu.EmitIntCompare(inst, SpirVOp.SLessThan, signed: true);
                return;
            case DxbcOpcode.IGe:
                _alu.EmitIntCompare(inst, SpirVOp.SGreaterThanEqual, signed: true);
                return;
            case DxbcOpcode.ULt:
                _alu.EmitIntCompare(inst, SpirVOp.ULessThan, signed: false);
                return;
            case DxbcOpcode.UGe:
                _alu.EmitIntCompare(inst, SpirVOp.UGreaterThanEqual, signed: false);
                return;
            case DxbcOpcode.CountBits:
                _alu.EmitUnaryInt(inst, SpirVOp.BitCount, signed: false);
                return;
            case DxbcOpcode.BfRev:
                _alu.EmitUnaryInt(inst, SpirVOp.BitReverse, signed: false);
                return;
            case DxbcOpcode.FirstBitLo:
                _alu.EmitGlslUnaryInt(inst, SpirVGlslStd450Op.FindILsb, signed: false);
                return;
            case DxbcOpcode.FirstBitHi:
                _alu.EmitFirstBitHi(inst, signed: false);
                return;
            case DxbcOpcode.FirstBitSHi:
                _alu.EmitFirstBitHi(inst, signed: true);
                return;
            case DxbcOpcode.UBfe:
                _alu.EmitBitFieldExtract(inst, signed: false);
                return;
            case DxbcOpcode.IBfe:
                _alu.EmitBitFieldExtract(inst, signed: true);
                return;
            case DxbcOpcode.Bfi:
                _alu.EmitBitFieldInsert(inst);
                return;
            case DxbcOpcode.UAddC:
                _alu.EmitAddCarrySubBorrow(inst, isAdd: true);
                return;
            case DxbcOpcode.USubB:
                _alu.EmitAddCarrySubBorrow(inst, isAdd: false);
                return;
            case DxbcOpcode.Sample:
            case DxbcOpcode.SampleL:
            case DxbcOpcode.SampleB:
            case DxbcOpcode.SampleD:
            case DxbcOpcode.SampleC:
            case DxbcOpcode.SampleCLz:
                _texture.EmitSample(inst);
                return;
            case DxbcOpcode.Gather4:
            case DxbcOpcode.Gather4C:
            case DxbcOpcode.Gather4Po:
            case DxbcOpcode.Gather4PoC:
                _texture.EmitGather4(inst);
                return;
            case DxbcOpcode.Ld:
            case DxbcOpcode.LdMs:
                _texture.EmitLd(inst);
                return;
            case DxbcOpcode.ResInfo:
                _texture.EmitResInfo(inst);
                return;
            case DxbcOpcode.BufInfo:
                _buffer.EmitBufInfo(inst);
                return;
            case DxbcOpcode.SampleInfo:
                _texture.EmitSampleInfo(inst);
                return;
            case DxbcOpcode.SamplePos:
                _texture.EmitSamplePos(inst);
                return;
            case DxbcOpcode.EvalCentroid:
            case DxbcOpcode.EvalSampleIndex:
            case DxbcOpcode.EvalSnapped:
                _texture.EmitEval(inst);
                return;
            case DxbcOpcode.Lod:
                _texture.EmitLod(inst);
                return;
            case DxbcOpcode.LdStructured:
                _buffer.EmitLdStructured(inst);
                return;
            case DxbcOpcode.StoreStructured:
                _buffer.EmitStoreStructured(inst);
                return;
            case DxbcOpcode.LdRaw:
                _buffer.EmitLdRaw(inst);
                return;
            case DxbcOpcode.StoreRaw:
                _buffer.EmitStoreRaw(inst);
                return;
            case DxbcOpcode.LdUavTyped:
                _buffer.EmitLdUavTyped(inst);
                return;
            case DxbcOpcode.StoreUavTyped:
                _buffer.EmitStoreUavTyped(inst);
                return;
            case DxbcOpcode.Sync:
                _compute.EmitSync(inst);
                return;
            case DxbcOpcode.AtomicIAdd:
            case DxbcOpcode.AtomicAnd:
            case DxbcOpcode.AtomicOr:
            case DxbcOpcode.AtomicXor:
            case DxbcOpcode.AtomicIMin:
            case DxbcOpcode.AtomicIMax:
            case DxbcOpcode.AtomicUMin:
            case DxbcOpcode.AtomicUMax:
            case DxbcOpcode.AtomicCmpStore:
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
                _compute.EmitAtomic(inst);
                return;
            case DxbcOpcode.ImmAtomicAlloc:
                _compute.EmitAtomicCounter(inst, isAlloc: true);
                return;
            case DxbcOpcode.ImmAtomicConsume:
                _compute.EmitAtomicCounter(inst, isAlloc: false);
                return;
            default:
                throw SpirVTranslationDiagnostics.UnsupportedOpcode(_ctx.StageName, "DXBC", inst.Opcode.ToString());
        }
    }
}
