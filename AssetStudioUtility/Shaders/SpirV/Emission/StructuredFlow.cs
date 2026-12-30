using System.Collections.Generic;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    private enum RegionKind { Visit, Join, LoopJoin, Copy, Body, If, Else, EndIf, Loop, EndLoop, Break, Continue }
    private readonly record struct RegionAction(RegionKind Kind, Block Block, Block? From = null);
    private readonly record struct RegionScope(uint Join, uint Header, uint Exit);

    // SPIR-V 1.6 §2.11, structured control flow. A region owns each reachable block
    // exactly once. Its arms may meet at its merge, exit a loop or terminate.
    // Shared tails outside these boundaries and switches need explicit edge dispatch.
    private List<RegionAction>? PlanRegions(Block entry, Dictionary<uint, Block> blocks)
    {
        var scheduled = new HashSet<uint>();
        var boundaries = new HashSet<uint>();
        var reached = new HashSet<uint>();
        var work = new Stack<(RegionAction Action, RegionScope Scope)>();
        var plan = new List<RegionAction>(blocks.Count);
        work.Push((new(RegionKind.Visit, entry), default));
        while (work.TryPop(out var item))
        {
            cancellation.ThrowIfCancellationRequested();
            var (action, scope) = item;
            var block = action.Block;
            if (action.Kind is RegionKind.Join or RegionKind.LoopJoin)
            {
                if (!reached.Remove(block.Id))
                {
                    if (action.Kind == RegionKind.LoopJoin) return null;
                    continue;
                }
            }
            else if (action.Kind != RegionKind.Visit)
            {
                plan.Add(action);
                continue;
            }
            if (action.From != null && FinishEdge(action, scope, reached, plan)) continue;
            if (!scheduled.Add(block.Id)) return null;
            var exit = block.Body[^1];
            var merge = block.Body.Count > 1 ? block.Body[^2] : default;
            if (merge.Op is 246 or 247 && !boundaries.Add(merge[0])) return null;
            if (merge.Op == 246)
            {
                // ESSL 3.00 drivers can defer compilation of a dynamic switch
                // until draw. Keep a conditional loop header as an if/break
                // when one arm exits the loop directly, including its Phi copies.
                bool conditional = IsEs300 && exit.Op == 250 && (exit[1] == merge[0] || exit[2] == merge[0]);
                if (exit.Op != 249 && !conditional) return null;
                plan.Add(new(RegionKind.Loop, block));
                work.Push((new(RegionKind.LoopJoin, blocks[merge[0]]), scope));
                work.Push((new(RegionKind.EndLoop, block), scope));
                scope = new(0, block.Id, merge[0]);
            }
            plan.Add(new(RegionKind.Body, block));
            if (exit.Op == 249)
                work.Push((new(RegionKind.Visit, blocks[exit[0]], block), scope));
            else if (exit.Op == 250 && merge.Op is 246 or 247)
            {
                plan.Add(new(RegionKind.If, block));
                if (merge.Op == 247)
                {
                    work.Push((new(RegionKind.Join, blocks[merge[0]]), scope));
                    scope = scope with { Join = merge[0] };
                }
                work.Push((new(RegionKind.EndIf, block), scope));
                work.Push((new(RegionKind.Visit, blocks[exit[2]], block), scope));
                work.Push((new(RegionKind.Else, block), scope));
                work.Push((new(RegionKind.Visit, blocks[exit[1]], block), scope));
            }
            else if (exit.Op is 250 or 251) return null;
        }
        return plan;
    }

    private static bool FinishEdge(RegionAction edge, RegionScope scope, HashSet<uint> reached, List<RegionAction> plan)
    {
        var targetBlock = edge.Block;
        if (targetBlock.Phis.Count != 0)
            plan.Add(edge with { Kind = RegionKind.Copy });
        if (targetBlock.Id == scope.Header)
            plan.Add(new(RegionKind.Continue, targetBlock));
        else if (targetBlock.Id == scope.Exit)
        {
            reached.Add(targetBlock.Id);
            plan.Add(new(RegionKind.Break, targetBlock));
        }
        else if (targetBlock.Id == scope.Join)
            reached.Add(targetBlock.Id);
        else
            return false;
        return true;
    }

    // An emitted if/else restores the incoming invocation set only if both arms
    // fall through. A call may discard, and a loop need not have a uniform trip
    // count. Retain the conservative result from the first such uncertainty.
    private void ExcludeReconverged(List<RegionAction> plan, HashSet<uint> divergent, HashSet<uint> uniform)
    {
        int varying = 0;
        foreach (var action in plan)
        {
            cancellation.ThrowIfCancellationRequested();
            var block = action.Block;
            if (action.Kind == RegionKind.Loop) return;
            if (action.Kind is RegionKind.If or RegionKind.EndIf)
            {
                if (!uniform.Contains(block.Id))
                    varying += action.Kind == RegionKind.If ? 1 : -1;
            }
            if (action.Kind != RegionKind.Body) continue;
            if (varying == 0)
                divergent.Remove(block.Id);
            else if (block.Outgoing.Count == 0 || block.Body.Exists(static d => d.Op == 57))
                return;
        }
    }

    private void WriteRegions(List<RegionAction> plan, Dictionary<uint, Block> blocks)
    {
        // A terminating discard has no color result. In a structured fragment
        // with a final return, FXC must not see a read of an unassigned output.
        bool finalReturn = IsHlsl && inEntry && Stage == SpirvStage.Fragment &&
            plan[^1].Kind == RegionKind.Body && plan[^1].Block.Body[^1].Op == 253;
        foreach (var action in plan)
        {
            cancellation.ThrowIfCancellationRequested();
            var block = action.Block;
            switch (action.Kind)
            {
                case RegionKind.Body:
                    foreach (var d in block.Body)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (finalReturn && d.Op is 252 or 4416)
                            Line("discard;");
                        else if (d.Op is not (249 or 250) && !Control(d, block, blocks, false))
                            Statement(d);
                    }
                    break;
                case RegionKind.Copy:
                    Open("");
                    AssignIncoming(action.From!, block);
                    Close();
                    break;
                case RegionKind.If:
                    Open($"if ({Value(block.Body[^1][0])})");
                    break;
                case RegionKind.Else:
                    Close();
                    Open("else");
                    break;
                case RegionKind.EndIf or RegionKind.EndLoop:
                    Close();
                    break;
                case RegionKind.Loop:
                    Open(IsHlsl ? "[loop] while (true)" : "for (;;)");
                    break;
                case RegionKind.Break:
                    Line("break;");
                    break;
                case RegionKind.Continue:
                    Line("continue;");
                    break;
                default:
                    throw Invalid(Def(block.Id), "Incomplete control-flow region.");
            }
        }
    }
}
