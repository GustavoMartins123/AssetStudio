using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    private readonly Dictionary<uint, WordInstruction> collectiveOperations = [];
    private readonly HashSet<uint> outputHelpers = [];

    private bool AccessesOutput(WordInstruction d)
    {
        if (d.Op == 57 && outputHelpers.Contains(d[2])) return true;
        int start = d.Op switch { 57 => 3, 61 or 65 or 66 or 83 => 2, 62 or 63 => 0, _ => -1 };
        if (start < 0) return false;
        int end = d.Op == 57 ? d.Count : d.Op == 63 ? 2 : start + 1;
        for (int n = start; n < end; n++)
        {
            var operand = Def(d[n]);
            if (operand.Op == 59 && operand[2] == 3) return true;
        }
        return false;
    }

    // SPIR-V 1.6 §2.11 and §3.42, function and control-flow instructions.
    private sealed class Block(uint id)
    {
        internal uint Id { get; } = id;
        internal List<WordInstruction> Body { get; } = [];
        internal List<WordInstruction> Phis { get; } = [];
        internal HashSet<uint> Incoming { get; } = [];
        internal HashSet<uint> Outgoing { get; } = [];
    }

    private void Function(ShaderFunction function)
    {
        inEntry = function.Id == query.Entry.Function;
        var declaration = Def(function.Id);
        var parameters = new List<string>();
        var blocks = Split(function, parameters);
        if (IsHlsl && function.Instructions.Any(static d => d.Op == 124))
            IndexLocalStores(blocks);
        var first = blocks.Values.First();
        if (inEntry)
        {
            if (parameters.Count != 0 || Def(declaration[0]).Op != 19)
                throw Invalid(declaration, "The shader entry must be void without parameters.");
            WriteEntryHeader();
            if (hasOutputs)
                Line("ShaderOutputs shaderOut;");
            foreach (var line in localDeclarations)
                Line(line);
        }
        else
        {
            parameters.AddRange(helperParameters);
            if (hasOutputs && function.Instructions.Any(AccessesOutput))
            {
                outputHelpers.Add(function.Id);
                parameters.Add(IsMetal ? "thread ShaderOutputs& shaderOut" : "inout ShaderOutputs shaderOut");
            }
            names[function.Id] = $"fn{function.Id}";
            Open($"{Type(declaration[0])} fn{function.Id}({string.Join(", ", parameters)})");
        }

        var regions = blocks.Count > 1 ? PlanRegions(first, blocks) : null;
        HashSet<uint>? divergent = null;
        foreach (var block in blocks.Values)
        {
            foreach (var phi in block.Phis)
                DeclareResult(phi);
            foreach (var operation in block.Body)
            {
                DeclareResult(operation);
                if (!RequiresConvergence(operation, out var effect))
                    continue;
                if (!inEntry)
                    collectiveOperations.TryAdd(function.Id, effect);
                if (block != first && (divergent ??= PossiblyDivergent(blocks, regions)).Contains(block.Id))
                    throw Unsupported(effect, "Invocation convergence after a dynamic branch");
            }
        }
        if (regions != null)
        {
            WriteRegions(regions, blocks);
            Close();
            return;
        }
        bool dispatch = blocks.Count > 1 || first.Outgoing.Count != 0;
        if (dispatch && IsHlsl)
        {
            WriteShaderModelFlow(first, blocks);
            Close();
            return;
        }
        if (dispatch)
        {
            Line($"uint activeBlock = {first.Id}u;");
            Open("for (;;)");
            Open("switch (activeBlock)");
        }
        foreach (var block in blocks.Values)
        {
            if (dispatch)
                Open($"case {block.Id}u:");
            WriteBlock(block, blocks, true);
            if (dispatch)
                Close();
        }
        if (dispatch)
        {
            Close();
            Close();
        }
        Close();
    }

    private void WriteBlock(Block block, Dictionary<uint, Block> blocks, bool dispatch)
    {
        foreach (var operation in block.Body)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Control(operation, block, blocks, dispatch))
                Statement(operation);
        }
    }

    // SM5 derivatives cannot execute inside an artificial varying-iteration loop.
    // Emit each acyclic predecessor once, in dependency order. Only a real cycle
    // and its successors require redispatch. A terminal block reached last is
    // unconditional because every other terminating path already returned.
    private void WriteShaderModelFlow(Block entry, Dictionary<uint, Block> blocks)
    {
        // A structured merge can be unreachable when every arm returns.
        // Only executable edges participate in ordering and cycle detection.
        var waiting = new Dictionary<uint, int> { [entry.Id] = 0 };
        var pending = new Stack<Block>();
        pending.Push(entry);
        while (pending.TryPop(out var predecessor))
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (uint next in predecessor.Outgoing)
            {
                if (waiting.TryAdd(next, 1))
                    pending.Push(blocks[next]);
                else
                    waiting[next]++;
            }
        }
        var ready = new Queue<Block>();
        ready.Enqueue(entry);
        Line($"uint activeBlock = {entry.Id}u;");
        while (ready.TryDequeue(out var block))
        {
            cancellation.ThrowIfCancellationRequested();
            waiting.Remove(block.Id);
            bool guard = block != entry && waiting.Count != 0;
            if (guard) Open($"if (activeBlock == {block.Id}u)");
            WriteBlock(block, blocks, false);
            if (guard) Close();
            foreach (var next in block.Outgoing)
                if (--waiting[next] == 0)
                    ready.Enqueue(blocks[next]);
        }
        if (waiting.Count == 0) return;
        // Make an actual exit visible to SM5. Its definite-return analysis
        // cannot prove that a state dispatcher eventually reaches a return.
        var exit = blocks.Values.FirstOrDefault(b => waiting.ContainsKey(b.Id) && b.Body[^1].Op is 253 or 254);
        if (exit == null)
            throw Unsupported(Def(entry.Id), "Loop without a provable return block in Shader Model 5");
        Open($"[loop] while (activeBlock != {exit.Id}u)");
        foreach (var block in blocks.Values)
        {
            if (!waiting.ContainsKey(block.Id) || block == exit) continue;
            foreach (var instruction in block.Body)
                if (RequiresConvergence(instruction, out var effect))
                    throw Unsupported(effect, "Convergent operation inside Shader Model 5 loop dispatch");
            Open($"if (activeBlock == {block.Id}u)");
            WriteBlock(block, blocks, true);
            Close();
        }
        Close();
        WriteBlock(exit, blocks, false);
    }

    // Callees precede callers. Preserve the source instruction even across nested calls.
    private bool RequiresConvergence(WordInstruction operation, out WordInstruction effect)
    {
        effect = operation;
        return operation.Op is 87 or 89 or >= 207 and <= 215 or 224 or >= 333 and <= 338 ||
            operation.Op == 57 && collectiveOperations.TryGetValue(operation[2], out effect);
    }

    // A merge in the input graph need not be reached on the same dispatch iteration
    // by every invocation. Propagate uncertainty through merges and loop back edges.
    private HashSet<uint> PossiblyDivergent(Dictionary<uint, Block> blocks, List<RegionAction>? regions)
    {
        var found = new HashSet<uint>();
        var uniform = new HashSet<uint>();
        var pending = new Stack<uint>();
        foreach (var block in blocks.Values)
        {
            if (block.Outgoing.Count <= 1) continue;
            if (UniformCondition(block))
            {
                uniform.Add(block.Id);
                continue;
            }
            foreach (var next in block.Outgoing)
                if (found.Add(next)) pending.Push(next);
        }
        while (pending.TryPop(out uint id))
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var next in blocks[id].Outgoing)
                if (found.Add(next)) pending.Push(next);
        }
        if (regions != null)
            ExcludeReconverged(regions, found, uniform);
        return found;
    }

    private void WriteEntryHeader()
    {
        names[query.Entry.Function] = EntryName;
        if (IsHlsl && Stage == SpirvStage.Compute)
            Line($"[numthreads({string.Join(", ", Signature.WorkgroupSize)})]");
        if (IsHlsl && Signature.Modes.Any(static i => i[1] == 9))
            Line("[earlydepthstencil]");
        var attribute = IsMetal ? Stage switch
        {
            SpirvStage.Vertex => "vertex ",
            SpirvStage.Fragment => "fragment ",
            _ => "kernel "
        } : "";
        Open($"{attribute}{(hasOutputs ? "ShaderOutputs" : "void")} {EntryName}({string.Join(", ", entryParameters)})");
    }

    private Dictionary<uint, Block> Split(ShaderFunction function, List<string> parameters)
    {
        var blocks = new Dictionary<uint, Block>();
        Block? block = null;
        foreach (var d in function.Instructions)
        {
            cancellation.ThrowIfCancellationRequested();
            switch (d.Op)
            {
                case 0 or 8 or 317 or 54 or 56:
                    break;
                case 55 when block == null:
                    parameters.Add(FunctionParameter(d));
                    break;
                case 248:
                    block = new Block(d[0]);
                    blocks.Add(block.Id, block);
                    break;
                case 245 when block != null && block.Body.Count == 0:
                    block.Phis.Add(d);
                    break;
                default:
                    if (block == null || d.Op == 245)
                        throw Invalid(d, "Instruction outside a block or misplaced Phi.");
                    if (block.Body.Count > 0 && block.Body[^1].Op is >= 249 and <= 255 or 4416)
                        throw Invalid(d, "Operation after block terminator.");
                    block.Body.Add(d);
                    break;
            }
        }
        if (blocks.Count == 0)
            throw Invalid(Def(function.Id), "Function has no implementation.");
        foreach (var b in blocks.Values)
            Connect(b, blocks);
        foreach (var b in blocks.Values)
            ValidatePhi(b);
        if (blocks.Values.First().Incoming.Count != 0)
            throw Invalid(Def(function.Id), "The first block has predecessors.");
        return blocks;
    }

    private string FunctionParameter(WordInstruction d)
    {
        var type = Def(d[0]);
        var name = names[d[1]] = $"p{d[1]}";
        if (type.Op != 32)
            return Declaration(d[0], name);
        if (type[1] != 7)
            throw Unsupported(d, "Non-local pointer parameter");
        return IsMetal ? $"thread {Type(type[2])}& {name}" : $"inout {Declaration(type[2], name)}";
    }

    private void Connect(Block block, Dictionary<uint, Block> blocks)
    {
        if (block.Body.Count == 0)
            throw Invalid(Def(block.Id), "Missing block terminator.");
        var exit = block.Body[^1];
        switch (exit.Op)
        {
            case 249:
                block.Outgoing.Add(exit[0]);
                break;
            case 250:
                block.Outgoing.Add(exit[1]);
                block.Outgoing.Add(exit[2]);
                break;
            case 251:
                if (Def(Def(exit[0])[0])[1] != 32 || exit.Count % 2 != 0)
                    throw Unsupported(exit, "Switch selector or case width");
                for (int i = 1; i < exit.Count; i += 2)
                    block.Outgoing.Add(exit[i]);
                break;
            case 252 or 253 or 254 or 255 or 4416:
                break;
            default:
                throw Invalid(exit, "Missing control-flow terminator.");
        }
        foreach (uint successor in block.Outgoing)
        {
            if (!blocks.TryGetValue(successor, out var targetBlock))
                throw Invalid(exit, "Branch to another function or undefined block.");
            targetBlock.Incoming.Add(block.Id);
        }
        foreach (var d in block.Body)
        {
            if (d.Op is not (246 or 247)) continue;
            if (block.Body.Count < 2 || block.Body[^2].Word != d.Word ||
                !blocks.ContainsKey(d[0]) || d[0] == block.Id ||
                (d.Op == 246 && (!blocks.ContainsKey(d[1]) || d[0] == d[1])) ||
                (d.Op == 247 && exit.Op is not (250 or 251)))
                throw Invalid(d, "Invalid structured merge or continue target.");
        }
    }

    private static void ValidatePhi(Block block)
    {
        foreach (var d in block.Phis)
        {
            var sources = new HashSet<uint>();
            for (int i = 3; i < d.Count; i += 2)
                if (!sources.Add(d[i]))
                    throw Invalid(d, "Duplicate Phi predecessor.");
            if (sources.Count == 0 || d.Count % 2 != 0 || !sources.SetEquals(block.Incoming))
                throw Invalid(d, "Phi does not match the incoming edges.");
        }
    }

    private void DeclareResult(WordInstruction d)
    {
        if (d.Count < 2 || !query.Program.Definitions.TryGetValue(d[1], out var def) || def.Word != d.Word)
            return;
        var type = Def(d[0]);
        if (type.Op is 19 or 25 or 26 or 27 || (type.Op == 32 && d.Op != 59))
            return;
        if (d.Op == 59 && type[1] != 7)
            throw Invalid(d, "Only Function variables may be declared in a block.");
        var name = names[d[1]] = $"v{d[1]}";
        bool precise = query.Program.Decoration(d[1], 42) != null;
        if (precise && (IsEs || IsMetal))
            throw Unsupported(d, "NoContraction in this source profile");
        Line((precise ? "precise " : "") + Declaration(d.Op == 59 ? type[2] : d[0], name) + ";");
    }

    private bool Control(WordInstruction d, Block block, Dictionary<uint, Block> blocks, bool dispatch)
    {
        switch (d.Op)
        {
            case 246 or 247:
                break;
            case 249:
                Transfer(block, blocks[d[0]], dispatch);
                break;
            case 250:
                Open($"if ({Value(d[0])})");
                Transfer(block, blocks[d[1]], dispatch);
                Close();
                Open("else");
                Transfer(block, blocks[d[2]], dispatch);
                Close();
                break;
            case 251:
                for (int i = 2; i < d.Count; i += 2)
                {
                    Open($"{(i == 2 ? "if" : "else if")} (uint({Value(d[0])}) == {d[i]}u)");
                    Transfer(block, blocks[d[i + 1]], dispatch);
                    Close();
                }
                if (d.Count > 2) Open("else");
                Transfer(block, blocks[d[1]], dispatch);
                if (d.Count > 2) Close();
                break;
            case 252 or 4416 when Stage == SpirvStage.Fragment:
                Line(IsMetal ? "discard_fragment();" : "discard;");
                if (inEntry && !IsGl)
                    Line(hasOutputs ? "return shaderOut;" : "return;");
                break;
            case 253:
                Line(inEntry && hasOutputs ? "return shaderOut;" : "return;");
                break;
            case 254:
                Line($"return {Value(d[0])};");
                break;
            default:
                return false;
        }
        return true;
    }

    private void Transfer(Block source, Block destination, bool dispatch)
    {
        AssignIncoming(source, destination);
        Line($"activeBlock = {destination.Id}u;");
        // SM5 uses conditional dispatch. Its compiler rejects continue inside a switch.
        if (dispatch) Line(IsHlsl ? "continue;" : "break;");
    }

    private void AssignIncoming(Block source, Block destination)
    {
        // The complete incoming tuple is evaluated before overwriting any loop-carried value.
        foreach (var phi in destination.Phis)
        {
            for (int i = 3; i < phi.Count; i += 2)
            {
                if (phi[i] != source.Id) continue;
                Line($"{Type(phi[0])} edge{phi[1]} = {Value(phi[i - 1])};");
                break;
            }
        }
        foreach (var phi in destination.Phis)
            Line($"{Value(phi[1])} = edge{phi[1]};");
    }
}
