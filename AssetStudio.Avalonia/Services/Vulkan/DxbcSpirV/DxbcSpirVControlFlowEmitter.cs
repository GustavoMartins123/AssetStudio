using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Emits structured SPIR-V control flow (subroutines, Hull Shader phase lowering,
/// selection/loop/switch merges, break/continue/return/discard, and geometry vertex/primitive emission).
/// </summary>
internal sealed class DxbcSpirVControlFlowEmitter(
    DxbcSpirVTranslationContext ctx,
    DxbcSpirVOperandCodec codec)
{
    private readonly DxbcSpirVTranslationContext _ctx = ctx;
    private readonly DxbcSpirVOperandCodec _codec = codec;

    private readonly Stack<IfFrame> _ifStack = new();
    private readonly Stack<LoopFrame> _loopStack = new();
    private readonly Stack<SwitchFrame> _switchStack = new();
    private readonly Stack<uint> _breakTargets = new();
    private uint _activeHullPhaseContinue;
    private uint _hullPhaseDoneVar;
    private int _hullPhaseBaseLoop;
    private int _hullPhaseBaseSwitch;
    private uint _hullConstFalse;
    private uint _hullConstTrue;

    private sealed class IfFrame(uint elseLabel, uint mergeLabel)
    {
        public uint ElseLabel { get; } = elseLabel;
        public uint MergeLabel { get; } = mergeLabel;
        public bool SawElse { get; set; }
    }

    private sealed record LoopFrame(uint HeaderLabel, uint ContinueLabel, uint MergeLabel);

    private sealed class SwitchFrame(uint selectorId, uint mergeLabel)
    {
        public uint SelectorId { get; } = selectorId;
        public uint MergeLabel { get; } = mergeLabel;
        public uint DefaultLabel { get; set; }
        public List<(uint Value, uint Label)> Cases { get; } = new();
        public bool HasOpenBlock { get; set; }
        public List<uint> SavedBody { get; } = new();
    }

    internal void EmitSubroutinesAndMainBody(uint tFn, Action<DxbcInstruction> emitInstruction)
    {
        if (_ctx.Program.Stage == DxbcShaderStage.Hull)
        {
            EmitHullStageBody(emitInstruction);
            return;
        }

        var instructions = _ctx.Program.Instructions;
        var labels = new List<(uint LabelId, int StartIdx, int EndIdx)>();
        int mainEnd = instructions.Count;
        for (int i = 0; i < instructions.Count; i++)
        {
            if (instructions[i].Opcode == DxbcOpcode.Label)
            {
                if (labels.Count == 0)
                {
                    mainEnd = i;
                }
                else
                {
                    var prev = labels[^1];
                    labels[^1] = (prev.LabelId, prev.StartIdx, i);
                }
                uint lblId = instructions[i].Operands.Length > 0 && instructions[i].Operands[0].Indices.Length > 0
                    ? instructions[i].Operands[0].Indices[0].Immediate
                    : (uint)labels.Count;
                labels.Add((lblId, i + 1, instructions.Count));
                _ctx.LabelFnIds[lblId] = _ctx.AllocId();
            }
        }

        if (labels.Count > 0)
        {
            foreach (var lbl in labels)
            {
                _ctx.InSubroutine = true;
                _ctx.BlockTerminated = false;
                int mark = _ctx.FuncBody.Count;
                for (int i = lbl.StartIdx; i < lbl.EndIdx; i++)
                {
                    emitInstruction(instructions[i]);
                }
                if (!_ctx.BlockTerminated)
                {
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
                }
                SpirVModuleBuilder.Emit(_ctx.SubroutineWords, SpirVOp.Function, _ctx.TVoid, _ctx.LabelFnIds[lbl.LabelId], SpirVFunctionControl.None, tFn);
                SpirVModuleBuilder.Emit(_ctx.SubroutineWords, SpirVOp.Label, _ctx.AllocId());
                for (int w = mark; w < _ctx.FuncBody.Count; w++)
                {
                    _ctx.SubroutineWords.Add(_ctx.FuncBody[w]);
                }
                _ctx.FuncBody.RemoveRange(mark, _ctx.FuncBody.Count - mark);
                SpirVModuleBuilder.Emit(_ctx.SubroutineWords, SpirVOp.FunctionEnd);
            }
            _ctx.InSubroutine = false;
        }

        _ctx.BlockTerminated = false;
        for (int i = 0; i < mainEnd; i++)
        {
            emitInstruction(instructions[i]);
        }
        if (!_ctx.BlockTerminated)
        {
            if (_ctx.Program.Stage != DxbcShaderStage.Geometry)
            {
                DxbcSpirVStageIoEmitter.FlushOutputs(_ctx, _codec);
            }
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
        }
    }

    internal void EmitGeometryEmit()
    {
        DxbcSpirVStageIoEmitter.FlushOutputs(_ctx, _codec);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.EmitVertex);
    }

    internal void EmitGeometryCut()
    {
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.EndPrimitive);
    }

    internal void EmitGeometryEmitThenCut()
    {
        DxbcSpirVStageIoEmitter.FlushOutputs(_ctx, _codec);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.EmitVertex);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.EndPrimitive);
    }

    internal void EmitRet()
    {
        DxbcSpirVStageIoEmitter.FlushOutputs(_ctx, _codec);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
        _ctx.BlockTerminated = true;
    }

    internal void EmitRetC(DxbcInstruction inst)
    {
        uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
        uint retLabel = _ctx.AllocId();
        uint afterLabel = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, afterLabel, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, retLabel, afterLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, retLabel);
        if (_activeHullPhaseContinue != 0)
        {
            EmitHullPhaseEarlyExitBranch();
        }
        else
        {
            DxbcSpirVStageIoEmitter.FlushOutputs(_ctx, _codec);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, afterLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitDiscard(DxbcInstruction inst)
    {
        uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
        uint killLabel = _ctx.AllocId();
        uint afterLabel = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, afterLabel, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, killLabel, afterLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, killLabel);
        if (_ctx.Program.Stage == DxbcShaderStage.Pixel && _ctx.Profile.UseDemoteToHelperInvocation)
        {
            if (_ctx.Profile.MaxSpirVVersion >= SpirVConstants.Version16)
            {
                _ctx.RequireSpirVVersion(SpirVConstants.Version16);
            }
            else
            {
                _ctx.AddExtension(SpirVConstants.ExtDemoteToHelperInvocation);
            }
            _ctx.AddCapability(SpirVCapability.DemoteToHelperInvocation);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.DemoteToHelperInvocation);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, afterLabel);
        }
        else
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Kill);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, afterLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitIf(DxbcInstruction inst)
    {
        uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
        uint thenLabel = _ctx.AllocId();
        uint elseLabel = _ctx.AllocId();
        uint mergeLabel = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, mergeLabel, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, thenLabel, elseLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, thenLabel);
        _ifStack.Push(new IfFrame(elseLabel, mergeLabel));
        _ctx.BlockTerminated = false;
    }

    internal void EmitElse()
    {
        if (_ifStack.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "Unmatched DXBC else.");
        }
        var frame = _ifStack.Peek();
        if (!_ctx.BlockTerminated)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, frame.MergeLabel);
        }
        frame.SawElse = true;
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, frame.ElseLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitEndIf()
    {
        if (_ifStack.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "Unmatched DXBC endif.");
        }
        var frame = _ifStack.Pop();
        if (!_ctx.BlockTerminated)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, frame.MergeLabel);
        }
        if (!frame.SawElse)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, frame.ElseLabel);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, frame.MergeLabel);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, frame.MergeLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitLoop()
    {
        uint headerLabel = _ctx.AllocId();
        uint bodyLabel = _ctx.AllocId();
        uint continueLabel = _ctx.AllocId();
        uint mergeLabel = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, headerLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, headerLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LoopMerge, mergeLabel, continueLabel, SpirVLoopControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, bodyLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, bodyLabel);
        _loopStack.Push(new LoopFrame(headerLabel, continueLabel, mergeLabel));
        _breakTargets.Push(mergeLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitEndLoop()
    {
        if (_loopStack.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "Unmatched DXBC endloop.");
        }
        var frame = _loopStack.Pop();
        _breakTargets.Pop();
        if (!_ctx.BlockTerminated)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, frame.ContinueLabel);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, frame.ContinueLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, frame.HeaderLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, frame.MergeLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitBreak()
    {
        if (_breakTargets.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "DXBC break outside loop or switch.");
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _breakTargets.Peek());
        _ctx.BlockTerminated = true;
    }

    internal void EmitBreakC(DxbcInstruction inst)
    {
        if (_breakTargets.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "DXBC breakc outside loop or switch.");
        }
        uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
        uint afterLabel = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, afterLabel, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, _breakTargets.Peek(), afterLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, afterLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitContinue()
    {
        if (_loopStack.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "DXBC continue outside loop.");
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _loopStack.Peek().ContinueLabel);
        _ctx.BlockTerminated = true;
    }

    internal void EmitContinueC(DxbcInstruction inst)
    {
        if (_loopStack.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "DXBC continuec outside loop.");
        }
        uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
        uint afterLabel = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, afterLabel, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, _loopStack.Peek().ContinueLabel, afterLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, afterLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitSwitch(DxbcInstruction inst)
    {
        uint sel = _codec.LoadScalarUint(inst.Operands[0]);
        uint mergeLabel = _ctx.AllocId();
        var frame = new SwitchFrame(sel, mergeLabel);
        frame.SavedBody.AddRange(_ctx.FuncBody);
        _ctx.FuncBody.Clear();
        _switchStack.Push(frame);
        _breakTargets.Push(mergeLabel);
        _ctx.BlockTerminated = true;
    }

    internal void EmitSwitchCase(DxbcInstruction inst)
    {
        if (_switchStack.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "Unmatched DXBC case.");
        }
        var frame = _switchStack.Peek();
        uint val = inst.Operands[0].ImmediateValues[0];
        uint lbl = _ctx.AllocId();
        if (frame.HasOpenBlock && !_ctx.BlockTerminated)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, lbl);
        }
        frame.Cases.Add((val, lbl));
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lbl);
        frame.HasOpenBlock = true;
        _ctx.BlockTerminated = false;
    }

    internal void EmitSwitchDefault()
    {
        if (_switchStack.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "Unmatched DXBC default.");
        }
        var frame = _switchStack.Peek();
        uint lbl = _ctx.AllocId();
        if (frame.HasOpenBlock && !_ctx.BlockTerminated)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, lbl);
        }
        frame.DefaultLabel = lbl;
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lbl);
        frame.HasOpenBlock = true;
        _ctx.BlockTerminated = false;
    }

    internal void EmitEndSwitch()
    {
        if (_switchStack.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, "Unmatched DXBC endswitch.");
        }
        var frame = _switchStack.Pop();
        _breakTargets.Pop();
        if (frame.HasOpenBlock && !_ctx.BlockTerminated)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, frame.MergeLabel);
        }
        var caseCode = new List<uint>(_ctx.FuncBody);
        _ctx.FuncBody.Clear();
        _ctx.FuncBody.AddRange(frame.SavedBody);

        uint defaultTarget = frame.DefaultLabel != 0 ? frame.DefaultLabel : frame.MergeLabel;
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, frame.MergeLabel, SpirVSelectionControl.None);

        int swOpCount = 2 + frame.Cases.Count * 2;
        if (swOpCount <= 130)
        {
            Span<uint> swOps = stackalloc uint[swOpCount];
            swOps[0] = frame.SelectorId;
            swOps[1] = defaultTarget;
            for (int i = 0; i < frame.Cases.Count; i++)
            {
                swOps[2 + i * 2] = frame.Cases[i].Value;
                swOps[2 + i * 2 + 1] = frame.Cases[i].Label;
            }
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Switch, swOps);
        }
        else
        {
            var swOps = new uint[swOpCount];
            swOps[0] = frame.SelectorId;
            swOps[1] = defaultTarget;
            for (int i = 0; i < frame.Cases.Count; i++)
            {
                swOps[2 + i * 2] = frame.Cases[i].Value;
                swOps[2 + i * 2 + 1] = frame.Cases[i].Label;
            }
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Switch, swOps);
        }

        _ctx.FuncBody.AddRange(caseCode);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, frame.MergeLabel);
        _ctx.BlockTerminated = false;
    }

    internal void EmitCall(DxbcInstruction inst)
    {
        uint lblId = inst.Operands.Length > 0 && inst.Operands[0].Indices.Length > 0 ? inst.Operands[0].Indices[0].Immediate : 0u;
        if (!_ctx.LabelFnIds.TryGetValue(lblId, out uint fnId))
        {
            throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"l{lblId}", "DXBC call");
        }
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.FunctionCall, _ctx.TVoid, res, fnId);
    }

    internal void EmitCallC(DxbcInstruction inst)
    {
        uint lblId = inst.Operands.Length > 1 && inst.Operands[1].Indices.Length > 0 ? inst.Operands[1].Indices[0].Immediate : 0u;
        if (!_ctx.LabelFnIds.TryGetValue(lblId, out uint fnId))
        {
            throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"l{lblId}", "DXBC callc");
        }
        uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
        uint callLabel = _ctx.AllocId();
        uint mergeLabel = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, mergeLabel, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, callLabel, mergeLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, callLabel);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.FunctionCall, _ctx.TVoid, res, fnId);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, mergeLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, mergeLabel);
        _ctx.BlockTerminated = false;
    }

    private uint EvalBranchCondition(DxbcOperand condOp, bool testNonZero)
    {
        uint scalar = _codec.LoadScalarUint(condOp);
        uint cmp = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, testNonZero ? SpirVOp.INotEqual : SpirVOp.IEqual, _ctx.TBool, cmp, scalar, _ctx.CUint0);
        return cmp;
    }

    private void EmitHullStageBody(Action<DxbcInstruction> emitInstruction)
    {
        var instructions = _ctx.Program.Instructions;
        int cpStart = -1, cpEnd = -1;
        var patchPhases = new List<(int Start, int End)>();
        int curPhase = 0; // 1=cp, 2=fork/join
        int phaseStart = 0;
        for (int i = 0; i < instructions.Count; i++)
        {
            uint op = instructions[i].Opcode;
            if (op is DxbcOpcode.HsDecls or DxbcOpcode.HsControlPointPhase or DxbcOpcode.HsForkPhase or DxbcOpcode.HsJoinPhase)
            {
                ClosePhase(i);
                curPhase = op switch
                {
                    DxbcOpcode.HsControlPointPhase => 1,
                    DxbcOpcode.HsForkPhase or DxbcOpcode.HsJoinPhase => 2,
                    _ => 0
                };
                phaseStart = i + 1;
            }
        }
        ClosePhase(instructions.Count);
        void ClosePhase(int end)
        {
            if (curPhase == 1) { cpStart = phaseStart; cpEnd = end; }
            else if (curPhase == 2) patchPhases.Add((phaseStart, end));
        }

        _ctx.InHullPatchConstantPhase = false;
        if (cpStart >= 0)
        {
            _ctx.BlockTerminated = false;
            EmitHullPhaseInstructions(cpStart, cpEnd, emitInstruction);
            if (!_ctx.BlockTerminated)
            {
                DxbcSpirVStageIoEmitter.FlushOutputs(_ctx, _codec);
            }
        }
        else
        {
            // Default pass-through copy: vocp[InvocationId][reg] = vicp[InvocationId][reg]
            uint invId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUint, invId, _ctx.HsInvocationIdVar);
            foreach (var (reg, outInfo) in _ctx.OutputRegs)
            {
                if (_ctx.IndexedInputRegs.TryGetValue(reg, out var inInfo))
                {
                    uint v = _codec.LoadIndexedInput(inInfo, invId);
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, outInfo.ShadowVarId, v);
                }
            }
            if (_ctx.HsOutPerVertexArrayVar != 0 && _ctx.InPerVertexArrayVar != 0 && _ctx.VsPositionShadowVar != 0)
            {
                uint ptrInPos = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.Input, _ctx.TVec4), ptrInPos, _ctx.InPerVertexArrayVar, invId, _ctx.CInt0);
                uint posV = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TVec4, posV, ptrInPos);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.VsPositionShadowVar, posV);
            }
            DxbcSpirVStageIoEmitter.FlushOutputs(_ctx, _codec);
        }

        if (patchPhases.Count > 0)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ControlBarrier, _ctx.ConstU32(SpirVScope.Workgroup), _ctx.ConstU32(SpirVScope.Invocation), _ctx.ConstU32(SpirVMemorySemantics.None));
            uint invId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUint, invId, _ctx.HsInvocationIdVar);
            uint isZero = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IEqual, _ctx.TBool, isZero, invId, _ctx.CUint0);
            uint thenLabel = _ctx.AllocId();
            uint mergeLabel = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, mergeLabel, SpirVSelectionControl.None);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, isZero, thenLabel, mergeLabel);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, thenLabel);

            _ctx.InHullPatchConstantPhase = true;
            foreach (var (start, end) in patchPhases)
            {
                _ctx.BlockTerminated = false;
                EmitHullPhaseInstructions(start, end, emitInstruction);
            }
            if (!_ctx.BlockTerminated)
            {
                DxbcSpirVStageIoEmitter.FlushOutputs(_ctx, _codec);
            }
            _ctx.InHullPatchConstantPhase = false;
            if (!_ctx.BlockTerminated)
            {
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, mergeLabel);
            }
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, mergeLabel);
        }

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
        _ctx.BlockTerminated = true;
    }

    private uint GetHullConstFalse()
    {
        if (_hullConstFalse == 0)
        {
            _hullConstFalse = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantFalse, _ctx.TBool, _hullConstFalse);
        }
        return _hullConstFalse;
    }

    private uint GetHullConstTrue()
    {
        if (_hullConstTrue == 0)
        {
            _hullConstTrue = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantTrue, _ctx.TBool, _hullConstTrue);
        }
        return _hullConstTrue;
    }

    private void EmitHullPhaseEarlyExitBranch()
    {
        if (_loopStack.Count > _hullPhaseBaseLoop || _switchStack.Count > _hullPhaseBaseSwitch)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _hullPhaseDoneVar, GetHullConstTrue());
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _breakTargets.Peek());
        }
        else
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _activeHullPhaseContinue);
        }
    }

    private void EmitHullPhaseInstructions(int start, int end, Action<DxbcInstruction> emitInstruction)
    {
        var instructions = _ctx.Program.Instructions;
        int baseIf = _ifStack.Count;
        int baseLoop = _loopStack.Count;
        int baseSwitch = _switchStack.Count;

        bool needsPhaseExit = false;
        bool needsDoneFlag = false;
        int scanIf = 0;
        int scanLoopOrSwitch = 0;
        for (int i = start; i < end; i++)
        {
            uint op = instructions[i].Opcode;
            if (op == DxbcOpcode.If) scanIf++;
            else if (op == DxbcOpcode.EndIf && scanIf > 0) scanIf--;
            else if (op is DxbcOpcode.Loop or DxbcOpcode.Switch) scanLoopOrSwitch++;
            else if (op is DxbcOpcode.EndLoop or DxbcOpcode.EndSwitch && scanLoopOrSwitch > 0) scanLoopOrSwitch--;
            else if (op == DxbcOpcode.RetC)
            {
                needsPhaseExit = true;
                if (scanLoopOrSwitch > 0) needsDoneFlag = true;
            }
            else if (op == DxbcOpcode.Ret && (scanIf > 0 || scanLoopOrSwitch > 0))
            {
                needsPhaseExit = true;
                if (scanLoopOrSwitch > 0) needsDoneFlag = true;
            }
        }

        if (!needsPhaseExit)
        {
            for (int i = start; i < end; i++)
            {
                var inst = instructions[i];
                bool atPhaseRoot = _ifStack.Count == baseIf && _loopStack.Count == baseLoop && _switchStack.Count == baseSwitch;
                if (inst.Opcode == DxbcOpcode.Ret && atPhaseRoot)
                {
                    break;
                }
                emitInstruction(inst);
            }
            return;
        }

        uint prevContinue = _activeHullPhaseContinue;
        uint prevDoneVar = _hullPhaseDoneVar;
        int prevBaseLoop = _hullPhaseBaseLoop;
        int prevBaseSwitch = _hullPhaseBaseSwitch;

        uint headerLabel = _ctx.AllocId();
        uint bodyLabel = _ctx.AllocId();
        uint continueLabel = _ctx.AllocId();
        uint mergeLabel = _ctx.AllocId();
        uint doneVar = 0;
        if (needsDoneFlag)
        {
            uint ptrFuncBool = _ctx.GetPointerType(SpirVStorageClass.Function, _ctx.TBool);
            doneVar = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncVars, SpirVOp.Variable, ptrFuncBool, doneVar, SpirVStorageClass.Function, GetHullConstFalse());
        }

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, headerLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, headerLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LoopMerge, mergeLabel, continueLabel, SpirVLoopControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, bodyLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, bodyLabel);
        _ctx.BlockTerminated = false;

        _activeHullPhaseContinue = continueLabel;
        _hullPhaseDoneVar = doneVar;
        _hullPhaseBaseLoop = baseLoop;
        _hullPhaseBaseSwitch = baseSwitch;
        try
        {
            for (int i = start; i < end; i++)
            {
                var inst = instructions[i];
                bool atPhaseRoot = _ifStack.Count == baseIf && _loopStack.Count == baseLoop && _switchStack.Count == baseSwitch;
                if (inst.Opcode == DxbcOpcode.Ret && atPhaseRoot)
                {
                    if (!_ctx.BlockTerminated)
                    {
                        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, continueLabel);
                        _ctx.BlockTerminated = true;
                    }
                    break;
                }
                if (inst.Opcode == DxbcOpcode.Ret)
                {
                    if (!_ctx.BlockTerminated)
                    {
                        EmitHullPhaseEarlyExitBranch();
                        _ctx.BlockTerminated = true;
                    }
                    continue;
                }
                emitInstruction(inst);
                if (doneVar != 0 && !_ctx.BlockTerminated && inst.Opcode is DxbcOpcode.EndLoop or DxbcOpcode.EndSwitch)
                {
                    uint doneVal = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TBool, doneVal, doneVar);
                    uint exitLabel = _ctx.AllocId();
                    uint resumeLabel = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, resumeLabel, SpirVSelectionControl.None);
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, doneVal, exitLabel, resumeLabel);
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, exitLabel);
                    EmitHullPhaseEarlyExitBranch();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, resumeLabel);
                    _ctx.BlockTerminated = false;
                }
            }
        }
        finally
        {
            _activeHullPhaseContinue = prevContinue;
            _hullPhaseDoneVar = prevDoneVar;
            _hullPhaseBaseLoop = prevBaseLoop;
            _hullPhaseBaseSwitch = prevBaseSwitch;
        }

        if (!_ctx.BlockTerminated)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, continueLabel);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, continueLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, GetHullConstFalse(), headerLabel, mergeLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, mergeLabel);
        _ctx.BlockTerminated = false;
    }
}
