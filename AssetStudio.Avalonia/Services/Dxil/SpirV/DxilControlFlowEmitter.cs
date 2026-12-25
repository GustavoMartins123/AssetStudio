using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Emits function bodies across three paths: entry-block <c>Alloca</c> hoisting + single-block fast path,
/// structured SPIR-V <c>OpLoopMerge</c>/<c>OpSelectionMerge</c> CFG emission, and a structured
/// state-machine <c>OpSwitch</c> fallback for switches/irreducible/multi-exit CFGs, with cross-block
/// SSA/PHI promotion and simultaneous PHI edge copies.
/// </summary>
internal sealed class DxilControlFlowEmitter
{
    private readonly DxilTranslationContext _ctx;
    private readonly DxilTypeResolver _types;
    private readonly DxilStageIoEmitter _stageIo;
    private readonly DxilControlFlowAnalyzer _cfgAnalyzer;
    private readonly DxilInstructionLowering _instructionLowering;
    private readonly DxilIntrinsicDispatcher _intrinsicDispatcher;
    private readonly Func<LlvmInstruction, SpvVal?> _dxilCallDelegate;

    internal DxilControlFlowEmitter(
        DxilTranslationContext ctx,
        DxilTypeResolver types,
        DxilStageIoEmitter stageIo,
        DxilControlFlowAnalyzer cfgAnalyzer,
        DxilInstructionLowering instructionLowering,
        DxilIntrinsicDispatcher intrinsicDispatcher)
    {
        _ctx = ctx;
        _types = types;
        _stageIo = stageIo;
        _cfgAnalyzer = cfgAnalyzer;
        _instructionLowering = instructionLowering;
        _intrinsicDispatcher = intrinsicDispatcher;
        _dxilCallDelegate = _intrinsicDispatcher.EmitDxilCall;
    }

    internal void EmitFunctionBody()
    {
        if (_ctx.Entry.BasicBlocks.Count == 0)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                "DXIL entry function has no basic blocks.");
        }

        // Declare all allocas in entry block first (SPIR-V requires Function OpVariables at entry top).
        foreach (var bb in _ctx.Entry.BasicBlocks)
        {
            foreach (var inst in bb.Instructions)
            {
                if (inst.InstKind == LlvmInstKind.Alloca)
                {
                    uint elemSpv = _types.ConvertLlvmTypeToSpvMemoryType(inst.ExplicitTypeId);
                    uint varId = _ctx.AllocFuncVar(elemSpv);
                    _ctx.MemVars[inst.Id] = (varId, elemSpv, inst.ExplicitTypeId, SpirVStorageClass.Function);
                }
            }
        }

        if (_ctx.Entry.BasicBlocks.Count == 1)
        {
            _ctx.MultiBlockMode = false;
            EmitBasicBlockInstructions(_ctx.Entry.BasicBlocks[0]);
            return;
        }

        _ctx.MultiBlockMode = true;
        PrepareMultiBlockPromotion();

        if (TryEmitStructuredCfg())
        {
            return;
        }

        // Fallback for irreducible / multi-exit / switch CFGs: structured state-machine dispatcher.
        _ctx.NextBlockVar = _ctx.AllocFuncVar(_ctx.TInt, _ctx.CInt0);
        uint loopHeader = _ctx.AllocId();
        uint loopBody = _ctx.AllocId();
        _ctx.SwitchMergeLabel = _ctx.AllocId();
        uint loopContinue = _ctx.AllocId();
        uint exitLabel = _ctx.AllocId();

        var bbLabels = new uint[_ctx.Entry.BasicBlocks.Count];
        for (int i = 0; i < bbLabels.Length; i++) bbLabels[i] = _ctx.AllocId();

        // Branch from entry to loop header
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, loopHeader);

        // Loop header: while (_nextBlock >= 0); OpLoopMerge MUST immediately precede the branch.
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, loopHeader);
        uint curBlk = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TInt, curBlk, _ctx.NextBlockVar);
        uint keepGoing = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SGreaterThanEqual, _ctx.TBool, keepGoing, curBlk, _ctx.CInt0);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LoopMerge, exitLabel, loopContinue, SpirVLoopControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, keepGoing, loopBody, exitLabel);

        // Loop body: structured switch dispatch to BB_0 .. BB_{N-1}
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, loopBody);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, _ctx.SwitchMergeLabel, SpirVSelectionControl.None);
        int switchLen = 2 + bbLabels.Length * 2;
        Span<uint> switchOps = switchLen <= 64 ? stackalloc uint[switchLen] : new uint[switchLen];
        switchOps[0] = curBlk;
        switchOps[1] = _ctx.SwitchMergeLabel;
        for (int i = 0; i < bbLabels.Length; i++)
        {
            switchOps[2 + i * 2] = (uint)i;
            switchOps[2 + i * 2 + 1] = bbLabels[i];
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Switch, switchOps);

        // Emit each basic block
        for (int b = 0; b < _ctx.Entry.BasicBlocks.Count; b++)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, bbLabels[b]);
            _ctx.SsaValues.Clear();
            _ctx.GepPointers.Clear();
            EmitBasicBlockInstructions(_ctx.Entry.BasicBlocks[b]);
        }

        // Switch merge -> loop continue -> loop header
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, _ctx.SwitchMergeLabel);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, loopContinue);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, loopContinue);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, loopHeader);

        // Exit block: flush outputs once and OpReturn
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, exitLabel);
        _stageIo.EmitFlushOutputs();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
    }

    private bool TryEmitStructuredCfg()
    {
        var plan = _cfgAnalyzer.TryBuildStructuredCfgPlan();
        if (plan == null) return false;

        int n = _ctx.Entry.BasicBlocks.Count;
        var bbLabels = new uint[n];
        for (int i = 0; i < n; i++) bbLabels[i] = _ctx.AllocId();
        var usedMergeLabels = new HashSet<uint>();

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, bbLabels[0]);
        EmitStructuredRegion(
            startBb: 0,
            stopBb: plan.VirtualExit,
            stopLabel: 0u,
            activeLoopHeader: -1,
            activeLoopContinueLabel: 0u,
            activeLoopExitBb: -1,
            activeLoopExitLabel: 0u,
            plan,
            bbLabels,
            usedMergeLabels);
        return true;
    }

    private void EmitStructuredRegion(
        int startBb,
        int stopBb,
        uint stopLabel,
        int activeLoopHeader,
        uint activeLoopContinueLabel,
        int activeLoopExitBb,
        uint activeLoopExitLabel,
        StructuredCfgPlan plan,
        uint[] bbLabels,
        HashSet<uint> usedMergeLabels)
    {
        int curBb = startBb;
        while (curBb != stopBb && curBb != plan.VirtualExit)
        {
            if (plan.LoopBodies.ContainsKey(curBb) && curBb != activeLoopHeader)
            {
                int h = curBb;
                int exitBb = plan.LoopExit[h];
                uint loopCont = _ctx.AllocId();
                uint targetExitLabel = ResolveStructuredTargetLabel(exitBb, stopBb, stopLabel, activeLoopExitBb, activeLoopExitLabel, bbLabels);
                bool needsBounce = exitBb == stopBb
                    || exitBb == activeLoopExitBb
                    || usedMergeLabels.Contains(targetExitLabel);
                uint exitLabel = needsBounce ? _ctx.AllocId() : targetExitLabel;
                usedMergeLabels.Add(exitLabel);

                uint lLoopBodyStart = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, bbLabels[h]);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LoopMerge, exitLabel, loopCont, SpirVLoopControl.None);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, lLoopBodyStart);
                int nextInside = EmitStructuredSingleBlock(h, lLoopBodyStart, exitBb, exitLabel, h, loopCont, exitBb, exitLabel, plan, bbLabels, usedMergeLabels);
                if (nextInside != exitBb && nextInside != h && nextInside != plan.VirtualExit)
                {
                    EmitStructuredRegion(nextInside, exitBb, exitLabel, h, loopCont, exitBb, exitLabel, plan, bbLabels, usedMergeLabels);
                }

                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, loopCont);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, bbLabels[h]);
                if (needsBounce)
                {
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, exitLabel);
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, targetExitLabel);
                    if (exitBb == stopBb || exitBb == activeLoopExitBb)
                    {
                        curBb = stopBb;
                        continue;
                    }
                }
                curBb = exitBb;
                continue;
            }

            curBb = EmitStructuredSingleBlock(curBb, bbLabels[curBb], stopBb, stopLabel, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels, usedMergeLabels);
        }
    }

    private int EmitStructuredSingleBlock(
        int curBb,
        uint blockLabel,
        int stopBb,
        uint stopLabel,
        int activeLoopHeader,
        uint activeLoopContinueLabel,
        int activeLoopExitBb,
        uint activeLoopExitLabel,
        StructuredCfgPlan plan,
        uint[] bbLabels,
        HashSet<uint> usedMergeLabels)
    {
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, blockLabel);
        _ctx.SsaValues.Clear();
        _ctx.GepPointers.Clear();
        EmitBasicBlockBodyWithoutTerminator(_ctx.Entry.BasicBlocks[curBb]);

        var term = plan.Terminators[curBb];
        if (term == null || term.InstKind == LlvmInstKind.Ret)
        {
            _stageIo.EmitFlushOutputs();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
            return plan.VirtualExit;
        }
        if (term.InstKind == LlvmInstKind.Unreachable)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Unreachable);
            return plan.VirtualExit;
        }

        if (!term.IsConditional)
        {
            if (term.TargetBlocks.Length < 1)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    "DXIL unconditional branch is missing target block.");
            }
            int target = term.TargetBlocks[0];
            EmitPhiEdgeCopies(curBb, target);
            if (target == activeLoopHeader)
            {
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, activeLoopContinueLabel);
                return stopBb;
            }
            if (target == stopBb && stopLabel != 0u)
            {
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, stopLabel);
                return stopBb;
            }
            if (target == activeLoopExitBb)
            {
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, activeLoopExitLabel);
                return stopBb;
            }
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, bbLabels[target]);
            return target;
        }

        uint cond = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(term, 0)), SpvScalarKind.Bool);
        if (term.TargetBlocks.Length < 2)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                "DXIL conditional branch is missing target blocks.");
        }
        int t = term.TargetBlocks[0];
        int f = term.TargetBlocks[1];
        int mergeBb = plan.ImmediatePostDom[curBb];
        uint lEdgeT = _ctx.AllocId();
        uint lEdgeF = _ctx.AllocId();
        var savedSsa = new Dictionary<int, SpvVal>(_ctx.SsaValues);

        if (mergeBb == plan.VirtualExit)
        {
            uint lSynthMerge = _ctx.AllocId();
            usedMergeLabels.Add(lSynthMerge);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, lSynthMerge, SpirVSelectionControl.None);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, lEdgeT, lEdgeF);

            EmitStructuredEdgeArm(curBb, t, lEdgeT, plan.VirtualExit, lSynthMerge, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels, usedMergeLabels);

            _ctx.SsaValues.Clear();
            foreach (var kv in savedSsa) _ctx.SsaValues[kv.Key] = kv.Value;
            _ctx.GepPointers.Clear();
            EmitStructuredEdgeArm(curBb, f, lEdgeF, plan.VirtualExit, lSynthMerge, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels, usedMergeLabels);

            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lSynthMerge);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
            return plan.VirtualExit;
        }

        bool bothDirectLoopJumps = activeLoopHeader >= 0
            && (t == activeLoopHeader || t == activeLoopExitBb)
            && (f == activeLoopHeader || f == activeLoopExitBb);
        if (bothDirectLoopJumps)
        {
            uint lUnreachMerge = _ctx.AllocId();
            usedMergeLabels.Add(lUnreachMerge);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, lUnreachMerge, SpirVSelectionControl.None);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, lEdgeT, lEdgeF);

            EmitStructuredEdgeArm(curBb, t, lEdgeT, -1, lUnreachMerge, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels, usedMergeLabels);

            _ctx.SsaValues.Clear();
            foreach (var kv in savedSsa) _ctx.SsaValues[kv.Key] = kv.Value;
            _ctx.GepPointers.Clear();
            EmitStructuredEdgeArm(curBb, f, lEdgeF, -1, lUnreachMerge, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels, usedMergeLabels);

            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lUnreachMerge);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Unreachable);
            return stopBb;
        }

        uint targetMergeLabel = ResolveStructuredTargetLabel(mergeBb, stopBb, stopLabel, activeLoopExitBb, activeLoopExitLabel, bbLabels);
        bool needsBounce = mergeBb == stopBb
            || mergeBb == activeLoopExitBb
            || usedMergeLabels.Contains(targetMergeLabel);
        uint mergeLabel = needsBounce ? _ctx.AllocId() : targetMergeLabel;
        usedMergeLabels.Add(mergeLabel);

        uint armLoopExitLabel = mergeBb == activeLoopExitBb ? mergeLabel : activeLoopExitLabel;

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, mergeLabel, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, lEdgeT, lEdgeF);

        EmitStructuredEdgeArm(curBb, t, lEdgeT, mergeBb, mergeLabel, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, armLoopExitLabel, plan, bbLabels, usedMergeLabels);

        _ctx.SsaValues.Clear();
        foreach (var kv in savedSsa) _ctx.SsaValues[kv.Key] = kv.Value;
        _ctx.GepPointers.Clear();
        EmitStructuredEdgeArm(curBb, f, lEdgeF, mergeBb, mergeLabel, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, armLoopExitLabel, plan, bbLabels, usedMergeLabels);

        if (needsBounce)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, mergeLabel);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, targetMergeLabel);
            if (mergeBb == stopBb || mergeBb == activeLoopExitBb)
            {
                return stopBb;
            }
        }

        return mergeBb;
    }

    private void EmitStructuredEdgeArm(
        int fromBb,
        int targetBb,
        uint edgeLabel,
        int mergeBb,
        uint mergeLabel,
        int activeLoopHeader,
        uint activeLoopContinueLabel,
        int activeLoopExitBb,
        uint activeLoopExitLabel,
        StructuredCfgPlan plan,
        uint[] bbLabels,
        HashSet<uint> usedMergeLabels)
    {
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, edgeLabel);
        EmitPhiEdgeCopies(fromBb, targetBb);
        if (targetBb == activeLoopHeader)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, activeLoopContinueLabel);
            return;
        }
        if (targetBb == mergeBb)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, mergeLabel);
            return;
        }
        if (targetBb == activeLoopExitBb)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, activeLoopExitLabel);
            return;
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, bbLabels[targetBb]);
        EmitStructuredRegion(targetBb, mergeBb, mergeLabel, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels, usedMergeLabels);
    }

    private static uint ResolveStructuredTargetLabel(
        int targetBb,
        int stopBb,
        uint stopLabel,
        int activeLoopExitBb,
        uint activeLoopExitLabel,
        uint[] bbLabels)
    {
        if (targetBb == stopBb && stopLabel != 0u) return stopLabel;
        if (targetBb == activeLoopExitBb && activeLoopExitLabel != 0u) return activeLoopExitLabel;
        return bbLabels[targetBb];
    }

    private void EmitBasicBlockBodyWithoutTerminator(LlvmBasicBlock bb)
    {
        foreach (var inst in bb.Instructions)
        {
            if (inst.InstKind is LlvmInstKind.Ret or LlvmInstKind.Br or LlvmInstKind.Switch or LlvmInstKind.Unreachable)
            {
                break;
            }
            _instructionLowering.EmitSingleNonTerminatorInstruction(inst, _dxilCallDelegate);
        }
    }

    private void PrepareMultiBlockPromotion()
    {
        var defBlock = new Dictionary<int, int>();
        var crossBlockUsed = new HashSet<int>();

        for (int b = 0; b < _ctx.Entry.BasicBlocks.Count; b++)
        {
            var bb = _ctx.Entry.BasicBlocks[b];
            foreach (var inst in bb.Instructions)
            {
                if (inst.Id >= 0) defBlock[inst.Id] = b;
                if (inst.InstKind == LlvmInstKind.Phi)
                {
                    if (!_ctx.PhisByBlock.TryGetValue(b, out var list))
                    {
                        list = [];
                        _ctx.PhisByBlock[b] = list;
                    }
                    list.Add(inst);
                    crossBlockUsed.Add(inst.Id);
                }
            }
        }

        void MarkUsedInBlock(int valId, int useBlock)
        {
            if (defBlock.TryGetValue(valId, out int db) && db != useBlock)
            {
                if (crossBlockUsed.Add(valId)
                    && (uint)valId < (uint)_ctx.Entry.LocalValues.Count
                    && _ctx.Entry.LocalValues[valId] is LlvmInstruction { InstKind: LlvmInstKind.Gep } gep)
                {
                    // Re-emitting a cross-block GEP in another block also evaluates its index operands.
                    foreach (int gepOp in gep.OperandValueIds)
                    {
                        if (defBlock.ContainsKey(gepOp)) crossBlockUsed.Add(gepOp);
                    }
                }
            }
        }

        for (int b = 0; b < _ctx.Entry.BasicBlocks.Count; b++)
        {
            foreach (var inst in _ctx.Entry.BasicBlocks[b].Instructions)
            {
                foreach (int opId in inst.OperandValueIds)
                {
                    MarkUsedInBlock(opId, b);
                }
                if (inst.InstKind == LlvmInstKind.Phi)
                {
                    foreach (var (vId, incBb) in inst.PhiIncoming)
                    {
                        MarkUsedInBlock(vId, incBb);
                    }
                }
            }
        }

        // Ensure dynamic descriptor handle index operands survive across basic blocks.
        foreach (var h in _ctx.Handles.Values)
        {
            if ((h.IsDynamicHeap || h.IsDynamicBinding) && h.IndexValueId >= 0 && defBlock.ContainsKey(h.IndexValueId))
            {
                crossBlockUsed.Add(h.IndexValueId);
            }
        }

        foreach (int valId in crossBlockUsed)
        {
            if (_ctx.Handles.ContainsKey(valId) || _ctx.MemVars.ContainsKey(valId) || (uint)valId >= (uint)_ctx.Entry.LocalValues.Count) continue;
            var val = _ctx.Entry.LocalValues[valId];
            if (val is LlvmInstruction { InstKind: LlvmInstKind.Gep }) continue;
            var slot = AllocatePromotedSlotForLlvmType(val.TypeId);
            if (slot != null)
            {
                _ctx.PromotedVars[valId] = slot;
            }
        }
    }

    private SpvPromotedSlot? AllocatePromotedSlotForLlvmType(int llvmTypeId)
    {
        if (llvmTypeId < 0) return null;
        var ty = _ctx.Module.GetType(llvmTypeId);
        switch (ty.Kind)
        {
            case LlvmTypeKind.Float or LlvmTypeKind.Half:
                return new SpvPromotedSlot(_ctx.AllocFuncVar(_ctx.TFloat, _ctx.CFloat0), _ctx.TFloat, SpvScalarKind.Float, 32);
            case LlvmTypeKind.Integer when ty.BitWidth == 1:
                return new SpvPromotedSlot(_ctx.AllocFuncVar(_ctx.TBool, _ctx.CBoolFalse), _ctx.TBool, SpvScalarKind.Bool, 1);
            case LlvmTypeKind.Integer when ty.BitWidth <= 32:
                return new SpvPromotedSlot(_ctx.AllocFuncVar(_ctx.TUint, _ctx.CUint0), _ctx.TUint, SpvScalarKind.Uint, ty.BitWidth);
            case LlvmTypeKind.Struct:
            {
                if (ty.Name == "dx.types.Handle") return null;
                var fields = new SpvPromotedSlot[ty.MemberTypeIds.Length];
                for (int i = 0; i < fields.Length; i++)
                {
                    fields[i] = AllocatePromotedSlotForLlvmType(ty.MemberTypeIds[i])
                        ?? new SpvPromotedSlot(_ctx.AllocFuncVar(_ctx.TUint, _ctx.CUint0), _ctx.TUint, SpvScalarKind.Uint, 32);
                }
                return new SpvPromotedSlot(0u, 0u, SpvScalarKind.Uint, 32, fields);
            }
            case LlvmTypeKind.Vector:
            {
                if (ty.ElementCount > 4096UL)
                {
                    throw SpirVTranslationDiagnostics.InvalidBytecode(
                        _ctx.StageName,
                        $"DXIL promoted vector element count {ty.ElementCount} exceeds safety limit.");
                }
                var fields = new SpvPromotedSlot[(int)ty.ElementCount];
                for (int i = 0; i < fields.Length; i++)
                {
                    fields[i] = AllocatePromotedSlotForLlvmType(ty.ElementTypeId)
                        ?? new SpvPromotedSlot(_ctx.AllocFuncVar(_ctx.TUint, _ctx.CUint0), _ctx.TUint, SpvScalarKind.Uint, 32);
                }
                return new SpvPromotedSlot(0u, 0u, SpvScalarKind.Uint, 32, fields);
            }
            default:
                return null;
        }
    }

    private void EmitBasicBlockInstructions(LlvmBasicBlock bb)
    {
        bool emittedTerminator = false;
        foreach (var inst in bb.Instructions)
        {
            switch (inst.InstKind)
            {
                case LlvmInstKind.Ret:
                    emittedTerminator = true;
                    if (!_ctx.MultiBlockMode)
                    {
                        _stageIo.EmitFlushOutputs();
                        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
                    }
                    else
                    {
                        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, _ctx.ConstS32(-1));
                        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _ctx.SwitchMergeLabel);
                    }
                    break;
                case LlvmInstKind.Br:
                    emittedTerminator = true;
                    EmitBranch(bb.Index, inst);
                    break;
                case LlvmInstKind.Switch:
                    emittedTerminator = true;
                    EmitSwitch(bb.Index, inst);
                    break;
                case LlvmInstKind.Unreachable:
                    emittedTerminator = true;
                    if (!_ctx.MultiBlockMode)
                    {
                        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Unreachable);
                    }
                    else
                    {
                        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, _ctx.ConstS32(-1));
                        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _ctx.SwitchMergeLabel);
                    }
                    break;
                default:
                    _instructionLowering.EmitSingleNonTerminatorInstruction(inst, _dxilCallDelegate);
                    break;
            }
            if (emittedTerminator)
            {
                break;
            }
        }

        if (!emittedTerminator)
        {
            if (!_ctx.MultiBlockMode)
            {
                _stageIo.EmitFlushOutputs();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Return);
            }
            else
            {
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, _ctx.ConstS32(-1));
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _ctx.SwitchMergeLabel);
            }
        }
    }

    private void EmitBranch(int fromBb, LlvmInstruction inst)
    {
        if (!_ctx.MultiBlockMode)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                "Branch instruction encountered in single-block mode.");
        }
        int blockCount = _ctx.Entry.BasicBlocks.Count;
        if (!inst.IsConditional)
        {
            if (inst.TargetBlocks.Length < 1 || (uint)inst.TargetBlocks[0] >= (uint)blockCount)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    "DXIL unconditional branch target block is out of range.");
            }
            int target = inst.TargetBlocks[0];
            EmitPhiEdgeCopies(fromBb, target);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, _ctx.ConstS32(target));
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _ctx.SwitchMergeLabel);
            return;
        }

        if (inst.OperandValueIds.Length < 1
            || inst.TargetBlocks.Length < 2
            || (uint)inst.TargetBlocks[0] >= (uint)blockCount
            || (uint)inst.TargetBlocks[1] >= (uint)blockCount)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                "DXIL conditional branch operands or target blocks are out of range.");
        }

        uint cond = _ctx.CoerceScalar(_ctx.EvalValue(inst.OperandValueIds[0]), SpvScalarKind.Bool);
        int trueBb = inst.TargetBlocks[0];
        int falseBb = inst.TargetBlocks[1];
        bool trueHasPhis = BlockHasPhisFrom(trueBb, fromBb);
        bool falseHasPhis = BlockHasPhisFrom(falseBb, fromBb);

        if (!trueHasPhis && !falseHasPhis)
        {
            uint sel = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TInt, sel, cond, _ctx.ConstS32(trueBb), _ctx.ConstS32(falseBb));
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, sel);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _ctx.SwitchMergeLabel);
            return;
        }

        uint lTrue = _ctx.AllocId();
        uint lFalse = _ctx.AllocId();
        uint lMerge = _ctx.AllocId();
        var savedSsa = new Dictionary<int, SpvVal>(_ctx.SsaValues);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, lMerge, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, cond, lTrue, lFalse);

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lTrue);
        EmitPhiEdgeCopies(fromBb, trueBb);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, _ctx.ConstS32(trueBb));
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, lMerge);

        _ctx.SsaValues.Clear();
        foreach (var kv in savedSsa) _ctx.SsaValues[kv.Key] = kv.Value;
        _ctx.GepPointers.Clear();

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lFalse);
        EmitPhiEdgeCopies(fromBb, falseBb);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, _ctx.ConstS32(falseBb));
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, lMerge);

        _ctx.SsaValues.Clear();
        foreach (var kv in savedSsa) _ctx.SsaValues[kv.Key] = kv.Value;
        _ctx.GepPointers.Clear();

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lMerge);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _ctx.SwitchMergeLabel);
    }

    private void EmitSwitch(int fromBb, LlvmInstruction inst)
    {
        if (!_ctx.MultiBlockMode)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                "Switch instruction encountered in single-block mode.");
        }
        int blockCount = _ctx.Entry.BasicBlocks.Count;
        if (inst.OperandValueIds.Length < 1
            || inst.TargetBlocks.Length < 1
            || (uint)inst.TargetBlocks[0] >= (uint)blockCount)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                "DXIL switch selector or default target block is out of range.");
        }

        uint cond = _ctx.CoerceScalar(_ctx.EvalValue(inst.OperandValueIds[0]), SpvScalarKind.Uint);
        int defaultBb = inst.TargetBlocks[0];
        uint lMerge = _ctx.AllocId();
        uint lDefault = _ctx.AllocId();
        var caseLabels = new uint[inst.SwitchCases.Length];
        var seenCases = new HashSet<uint>(inst.SwitchCases.Length);
        for (int i = 0; i < caseLabels.Length; i++)
        {
            if ((uint)inst.SwitchCases[i].BlockIndex >= (uint)blockCount)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    $"DXIL switch case target block {inst.SwitchCases[i].BlockIndex} is out of range.");
            }
            uint caseVal = unchecked((uint)inst.SwitchCases[i].CaseValue);
            if (!seenCases.Add(caseVal))
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    $"DXIL switch contains duplicate case literal {caseVal}.");
            }
            caseLabels[i] = _ctx.AllocId();
        }

        var savedSsa = new Dictionary<int, SpvVal>(_ctx.SsaValues);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, lMerge, SpirVSelectionControl.None);
        int swLen = 2 + caseLabels.Length * 2;
        Span<uint> swOps = swLen <= 64 ? stackalloc uint[swLen] : new uint[swLen];
        swOps[0] = cond;
        swOps[1] = lDefault;
        for (int i = 0; i < caseLabels.Length; i++)
        {
            swOps[2 + i * 2] = unchecked((uint)inst.SwitchCases[i].CaseValue);
            swOps[2 + i * 2 + 1] = caseLabels[i];
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Switch, swOps);

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lDefault);
        EmitPhiEdgeCopies(fromBb, defaultBb);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, _ctx.ConstS32(defaultBb));
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, lMerge);

        for (int i = 0; i < caseLabels.Length; i++)
        {
            _ctx.SsaValues.Clear();
            foreach (var kv in savedSsa) _ctx.SsaValues[kv.Key] = kv.Value;
            _ctx.GepPointers.Clear();

            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, caseLabels[i]);
            EmitPhiEdgeCopies(fromBb, inst.SwitchCases[i].BlockIndex);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.NextBlockVar, _ctx.ConstS32(inst.SwitchCases[i].BlockIndex));
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, lMerge);
        }

        _ctx.SsaValues.Clear();
        foreach (var kv in savedSsa) _ctx.SsaValues[kv.Key] = kv.Value;
        _ctx.GepPointers.Clear();

        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, lMerge);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, _ctx.SwitchMergeLabel);
    }

    private bool BlockHasPhisFrom(int targetBb, int fromBb)
    {
        if (!_ctx.PhisByBlock.TryGetValue(targetBb, out var phis)) return false;
        foreach (var phi in phis)
        {
            foreach (var (_, incBb) in phi.PhiIncoming)
            {
                if (incBb == fromBb) return true;
            }
        }
        return false;
    }

    private void EmitPhiEdgeCopies(int fromBb, int targetBb)
    {
        if (!_ctx.PhisByBlock.TryGetValue(targetBb, out var phis)) return;
        // Evaluate all incoming values first so simultaneous PHIs never clobber one another.
        var pending = new List<(SpvPromotedSlot Slot, SpvVal Val)>(phis.Count);
        foreach (var phi in phis)
        {
            if (!_ctx.PromotedVars.TryGetValue(phi.Id, out var slot)) continue;
            foreach (var (valId, incBb) in phi.PhiIncoming)
            {
                if (incBb == fromBb)
                {
                    pending.Add((slot, _ctx.EvalValue(valId)));
                    break;
                }
            }
        }
        foreach (var (slot, val) in pending)
        {
            _ctx.StoreToPromoted(slot, val);
        }
    }
}
