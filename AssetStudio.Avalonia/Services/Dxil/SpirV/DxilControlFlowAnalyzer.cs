using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Dxil;

internal sealed class StructuredCfgPlan
{
    public required int VirtualExit { get; init; }
    public required HashSet<int> Reachable { get; init; }
    public required Dictionary<int, HashSet<int>> LoopBodies { get; init; }
    public required Dictionary<int, int> LoopExit { get; init; }
    public required int[] ImmediatePostDom { get; init; }
    public required LlvmInstruction?[] Terminators { get; init; }
    public required bool[] ContainsDiscard { get; init; }
}

/// <summary>
/// Performs reachability, Cooper-Harvey-Kennedy iterative dominator analysis, natural loop discovery,
/// single-entry/single-exit/nesting checks, acyclicized post-dominator + immediate post-dominator
/// computation, and dry-run region verification for structured SPIR-V CFG emission.
/// </summary>
internal sealed class DxilControlFlowAnalyzer
{
    private readonly DxilTranslationContext _ctx;

    internal DxilControlFlowAnalyzer(DxilTranslationContext ctx)
    {
        _ctx = ctx;
    }

    internal StructuredCfgPlan? TryBuildStructuredCfgPlan()
    {
        int n = _ctx.Entry.BasicBlocks.Count;
        int vExit = n;
        var succs = new List<int>[n];
        var terminators = new LlvmInstruction?[n];
        var containsDiscard = new bool[n];

        for (int b = 0; b < n; b++)
        {
            succs[b] = [];
            foreach (var inst in _ctx.Entry.BasicBlocks[b].Instructions)
            {
                if (inst.InstKind == LlvmInstKind.Call && _ctx.GetCalleeName(inst).StartsWith("dx.op.", StringComparison.Ordinal)
                    && inst.OperandValueIds.Length > 0 && _ctx.TryGetConstantInt32(inst.OperandValueIds[0], out int dxOp) && dxOp == 82)
                {
                    containsDiscard[b] = true;
                }
                if (inst.InstKind == LlvmInstKind.Switch)
                {
                    return null; // Switch falls back to state-machine dispatcher.
                }
                if (inst.InstKind is LlvmInstKind.Br or LlvmInstKind.Ret or LlvmInstKind.Unreachable)
                {
                    terminators[b] = inst;
                    if (inst.InstKind == LlvmInstKind.Br)
                    {
                        foreach (int t in inst.TargetBlocks)
                        {
                            if ((uint)t >= (uint)n) return null;
                            if (!succs[b].Contains(t)) succs[b].Add(t);
                        }
                    }
                    break;
                }
            }
        }

        // Reachability from BB 0
        var reachable = new HashSet<int>();
        var queue = new Queue<int>();
        reachable.Add(0);
        queue.Enqueue(0);
        while (queue.Count > 0)
        {
            int u = queue.Dequeue();
            foreach (int v in succs[u])
            {
                if (reachable.Add(v)) queue.Enqueue(v);
            }
        }

        var preds = new List<int>[n];
        for (int b = 0; b < n; b++) preds[b] = [];
        foreach (int u in reachable)
        {
            foreach (int v in succs[u]) preds[v].Add(u);
        }

        // Dominators (Cooper-Harvey-Kennedy iterative fixed-point)
        var dom = new Dictionary<int, HashSet<int>>(reachable.Count);
        foreach (int b in reachable)
        {
            dom[b] = b == 0 ? [0] : [.. reachable];
        }
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (int b in reachable)
            {
                if (b == 0) continue;
                HashSet<int>? inter = null;
                foreach (int p in preds[b])
                {
                    if (inter == null) inter = [.. dom[p]];
                    else inter.IntersectWith(dom[p]);
                }
                inter ??= [];
                inter.Add(b);
                if (!inter.SetEquals(dom[b]))
                {
                    dom[b] = inter;
                    changed = true;
                }
            }
        }

        // Natural loops from back-edges (u -> h where h dominates u)
        var latchesByHeader = new Dictionary<int, List<int>>();
        foreach (int u in reachable)
        {
            foreach (int h in succs[u])
            {
                if (dom[u].Contains(h))
                {
                    if (!latchesByHeader.TryGetValue(h, out var list))
                    {
                        list = [];
                        latchesByHeader[h] = list;
                    }
                    list.Add(u);
                }
            }
        }

        var loopBodies = new Dictionary<int, HashSet<int>>();
        var loopExit = new Dictionary<int, int>();
        foreach (var (h, latches) in latchesByHeader)
        {
            var body = new HashSet<int> { h };
            var stack = new Stack<int>();
            foreach (int latch in latches)
            {
                if (body.Add(latch)) stack.Push(latch);
            }
            while (stack.Count > 0)
            {
                int cur = stack.Pop();
                foreach (int p in preds[cur])
                {
                    if (body.Add(p)) stack.Push(p);
                }
            }

            // Single-entry reducibility check
            foreach (int x in body)
            {
                if (x == h) continue;
                foreach (int p in preds[x])
                {
                    if (!body.Contains(p)) return null;
                }
            }

            // Single-exit check
            var exits = new HashSet<int>();
            foreach (int x in body)
            {
                foreach (int s in succs[x])
                {
                    if (!body.Contains(s)) exits.Add(s);
                }
            }
            if (exits.Count != 1) return null;
            loopBodies[h] = body;
            foreach (int e in exits) loopExit[h] = e;
        }

        // Proper nesting check for nested loops
        foreach (var (h1, b1) in loopBodies)
        {
            foreach (var (h2, b2) in loopBodies)
            {
                if (h1 == h2) continue;
                if (b1.Overlaps(b2) && !b1.IsSubsetOf(b2) && !b2.IsSubsetOf(b1))
                {
                    return null;
                }
            }
        }

        // Acyclicized CFG for post-dominators (back-edges u -> h redirected to loopExit[h])
        var dagSuccs = new List<int>[n + 1];
        for (int b = 0; b <= n; b++) dagSuccs[b] = [];
        foreach (int u in reachable)
        {
            foreach (int s in succs[u])
            {
                int target = (loopBodies.TryGetValue(s, out var hBody) && hBody.Contains(u))
                    ? loopExit[s]
                    : s;
                if (!dagSuccs[u].Contains(target)) dagSuccs[u].Add(target);
            }
            if (dagSuccs[u].Count == 0)
            {
                dagSuccs[u].Add(vExit);
            }
        }

        var allWithExit = new HashSet<int>(reachable) { vExit };
        var pdom = new Dictionary<int, HashSet<int>>(allWithExit.Count);
        foreach (int b in allWithExit)
        {
            pdom[b] = b == vExit ? [vExit] : [.. allWithExit];
        }
        changed = true;
        while (changed)
        {
            changed = false;
            foreach (int b in reachable)
            {
                HashSet<int>? inter = null;
                foreach (int s in dagSuccs[b])
                {
                    if (inter == null) inter = [.. pdom[s]];
                    else inter.IntersectWith(pdom[s]);
                }
                inter ??= [vExit];
                inter.Add(b);
                if (!inter.SetEquals(pdom[b]))
                {
                    pdom[b] = inter;
                    changed = true;
                }
            }
        }

        var ipdom = new int[n];
        Array.Fill(ipdom, vExit);
        foreach (int b in reachable)
        {
            int best = vExit;
            foreach (int cand in pdom[b])
            {
                if (cand == b) continue;
                bool isImmediate = true;
                foreach (int other in pdom[b])
                {
                    if (other == b || other == cand) continue;
                    if (!pdom[cand].Contains(other))
                    {
                        isImmediate = false;
                        break;
                    }
                }
                if (isImmediate)
                {
                    best = cand;
                    break;
                }
            }
            ipdom[b] = best;
        }

        var plan = new StructuredCfgPlan
        {
            VirtualExit = vExit,
            Reachable = reachable,
            LoopBodies = loopBodies,
            LoopExit = loopExit,
            ImmediatePostDom = ipdom,
            Terminators = terminators,
            ContainsDiscard = containsDiscard
        };

        // Dry-run validation: guarantees every reachable block is emitted exactly once in valid nested regions.
        var visited = new HashSet<int>();
        if (!ValidateStructuredRegion(0, vExit, -1, -1, plan, visited) || visited.Count != reachable.Count)
        {
            return null;
        }
        return plan;
    }

    internal static bool CanInlineLoopHeader(int h, int exitBb, StructuredCfgPlan plan)
    {
        if (plan.ContainsDiscard[h]) return false;
        var term = plan.Terminators[h];
        if (term == null || term.InstKind != LlvmInstKind.Br) return false;
        if (!term.IsConditional) return true;
        int t = term.TargetBlocks[0];
        int f = term.TargetBlocks[1];
        // Inline header conditional branch needs NO OpSelectionMerge when ipdom[h] == exitBb and at least one branch directly continues or exits.
        return plan.ImmediatePostDom[h] == exitBb && (t == h || t == exitBb || f == h || f == exitBb);
    }

    private static bool ValidateStructuredRegion(int startBb, int stopBb, int activeLoopHeader, int activeLoopExitBb, StructuredCfgPlan plan, HashSet<int> visited)
    {
        int curBb = startBb;
        while (curBb != stopBb && curBb != plan.VirtualExit)
        {
            if (activeLoopHeader >= 0 && !plan.LoopBodies[activeLoopHeader].Contains(curBb))
            {
                return false;
            }
            if (!visited.Add(curBb)) return false;

            if (plan.LoopBodies.ContainsKey(curBb) && curBb != activeLoopHeader)
            {
                int exitBb = plan.LoopExit[curBb];
                if (activeLoopHeader >= 0 && exitBb != activeLoopExitBb && !plan.LoopBodies[activeLoopHeader].Contains(exitBb))
                {
                    return false;
                }
                if (!ValidateStructuredBlockAfterEntry(curBb, stopBb: exitBb, activeLoopHeader: curBb, activeLoopExitBb: exitBb, plan, visited, out int nextInside))
                {
                    return false;
                }
                if (nextInside != exitBb && nextInside != curBb && nextInside != plan.VirtualExit)
                {
                    if (!ValidateStructuredRegion(nextInside, stopBb: exitBb, activeLoopHeader: curBb, activeLoopExitBb: exitBb, plan, visited))
                    {
                        return false;
                    }
                }
                curBb = exitBb;
                continue;
            }

            if (!ValidateStructuredBlockAfterEntry(curBb, stopBb, activeLoopHeader, activeLoopExitBb, plan, visited, out int nextBb))
            {
                return false;
            }
            curBb = nextBb;
        }
        return true;
    }

    private static bool ValidateStructuredBlockAfterEntry(int curBb, int stopBb, int activeLoopHeader, int activeLoopExitBb, StructuredCfgPlan plan, HashSet<int> visited, out int nextBb)
    {
        nextBb = stopBb;
        var term = plan.Terminators[curBb];
        if (term == null || term.InstKind is LlvmInstKind.Ret or LlvmInstKind.Unreachable)
        {
            nextBb = plan.VirtualExit;
            return true;
        }
        if (term.InstKind != LlvmInstKind.Br) return false;

        if (!term.IsConditional)
        {
            int target = term.TargetBlocks[0];
            if (target == activeLoopHeader || target == activeLoopExitBb || target == stopBb)
            {
                nextBb = stopBb;
                return true;
            }
            nextBb = target;
            return true;
        }

        int t = term.TargetBlocks[0];
        int f = term.TargetBlocks[1];
        int mergeBb = plan.ImmediatePostDom[curBb];
        if (activeLoopHeader >= 0 && mergeBb != plan.VirtualExit && mergeBb != activeLoopExitBb && mergeBb != stopBb && !plan.LoopBodies[activeLoopHeader].Contains(mergeBb))
        {
            return false;
        }

        int branchStop = mergeBb == plan.VirtualExit ? plan.VirtualExit : mergeBb;
        foreach (int arm in (ReadOnlySpan<int>)[t, f])
        {
            if (arm == activeLoopHeader || arm == activeLoopExitBb || arm == branchStop || arm == stopBb) continue;
            if (!ValidateStructuredRegion(arm, branchStop, activeLoopHeader, activeLoopExitBb, plan, visited))
            {
                return false;
            }
        }

        nextBb = mergeBb;
        return true;
    }
}
