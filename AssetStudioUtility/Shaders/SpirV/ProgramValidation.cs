using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SpirvProgram
{
    private void Validate(Dictionary<uint, WordInstruction> forward, CancellationToken token)
    {
        if (!Instructions.Any(i => i.Op == 17))
            throw Invalid("Missing capability declaration.", 5);
        foreach (var e in Entries)
        {
            if (!Functions.ContainsKey(e.Function))
                throw Invalid("Entry does not reference a function.", 5, 15);
            var function = Definition(e.Function);
            if (Definition(function[0]).Op != 19 || Definition(function[3]).Count != 2)
                throw Invalid("Shader entry must return void and take no parameters.", function.Word, function.Op);
            foreach (var id in e.Interfaces)
                if (Definition(id).Op != 59) throw Invalid($"Invalid interface %{id}.", 5, 15);
        }
        foreach (var ((id, member, _), _) in annotations)
        {
            if (IsPartial && !Definitions.ContainsKey(id)) continue;
            var d = Definition(id);
            if (member is uint n && (d.Op != 30 || n >= d.Count - 1))
                throw Invalid("Member decoration outside its structure.", d.Word, d.Op);
        }
        foreach (var i in Instructions)
        {
            token.ThrowIfCancellationRequested();
            if (Shape(i.Op).Result == 1 && Definition(i[0]).Op is < 19 or > 39)
                throw Invalid("Result type is not a type.", i.Word, i.Op);
            switch (i.Op)
            {
                case 14 when i[0] is not (0 or 1 or 2 or 5348) || i[1] > 3:
                    throw Invalid("Invalid addressing or memory model.", i.Word, i.Op);
                case 21 when i[1] == 0 || i[2] > 1:
                case 22 when i[1] is not (16 or 32 or 64):
                case 23 when Definition(i[1]).Op is not (20 or 21 or 22):
                case 24 when Definition(i[1]).Op != 23 || Definition(Definition(i[1])[1]).Op != 22:
                case 23 or 24 when i[2] is not (2 or 3 or 4 or 8 or 16):
                case 25 when i.Count > 9 || i[3] > 2 || i[4] > 1 || i[5] > 1 || i[6] > 2:
                case 59 when i.Count > 4 || Definition(i[0]).Op != 32 || Definition(i[0])[1] != i[2]:
                case 245 when i.Count % 2 != 0:
                case 250 when i.Count is not (3 or 5):
                    throw Invalid("Invalid type, storage or operands.", i.Word, i.Op);
                case 43 or 50:
                    var t = Definition(i[0]);
                    if (t.Op is not (21 or 22) || (t[1] + 31UL) / 32 != (ulong)(i.Count - 2))
                        throw Invalid("Constant width does not match its type.", i.Word, i.Op);
                    break;
                case 44 or 51:
                    var composite = Definition(i[0]);
                    if (composite.Op is 23 or 24)
                    {
                        if (i.Count - 2 != composite[2])
                            throw Invalid("Composite constant component count mismatch.", i.Word, i.Op);
                        for (int index = 2; index < i.Count; index++)
                            if (ValueType(i[index], i) != composite[1])
                                throw Invalid("Composite constant component type mismatch.", i.Word, i.Op);
                    }
                    break;
                case 54:
                    var signature = Definition(i[3]);
                    if (signature.Op != 33 || signature[1] != i[0])
                        throw Invalid("Inconsistent function type.", i.Word, i.Op);
                    break;
                case 57:
                    if (!Functions.ContainsKey(i[2])) throw Invalid("Unknown callee.", i.Word, i.Op);
                    var contract = Definition(Definition(i[2])[3]);
                    if (contract.Op != 33 || contract[1] != i[0] || i.Count != contract.Count + 1)
                        throw Invalid("Call disagrees with the function signature.", i.Word, i.Op);
                    for (int arg = 3; !IsPartial && arg < i.Count; arg++)
                        if (ValueType(i[arg], i) != contract[arg - 1])
                            throw Invalid("Incorrect call argument type.", i.Word, i.Op);
                    break;
                case 12:
                    if (Definition(i[2]).Op != 11)
                        throw Invalid("Invalid extended instruction set.", i.Word, i.Op);
                    break;
                case 61 when !IsPartial:
                    ValidatePointer(i, i[2], i[0]);
                    break;
                case 62 when !IsPartial:
                    ValidatePointer(i, i[0], ValueType(i[1], i));
                    break;
                case 250 when !IsPartial && Definition(ValueType(i[0], i)).Op != 20:
                    throw Invalid("Branch requires a boolean condition.", i.Word, i.Op);
            }
            ValidateReferences(i);
        }
        ValidateTypeGraph(forward, token);
        foreach (var function in Functions.Values) ValidateBlocks(function, token);
    }

    private void ValidateReferences(WordInstruction i)
    {
        (int first, int end) = i.Op switch
        {
            16 or 331 or 8 or 220 or 221 => (0, 1),
            12 => (4, i.Count),
            23 or 24 or 25 or 27 or 29 => (1, 2),
            28 or 30 or 33 => (1, i.Count),
            32 => (2, 3),
            44 or 51 or 57 or 65 or 66 or 67 or 70 or 77 or 78 or 80 or 83 or 84 or 86
                or >= 100 and <= 107 or >= 109 and <= 122 or 124 or >= 126 and <= 152
                or >= 154 and <= 205 or >= 207 and <= 215 or 227 or >= 229 and <= 242 or 245
                or >= 333 and <= 338 => (2, i.Count),
            59 => (3, i.Count),
            61 or 68 or 81 or 400 => (2, 3),
            89 or 90 or 93 or 94 or 96 or 97 => (2, 5),
            79 or 82 or >= 87 and <= 98 => (2, 4),
            62 or 63 or 246 => (0, 2),
            64 or 99 or 250 => (0, 3),
            224 or 225 or 228 or 249 or 254 => (0, i.Count),
            247 or 251 => (0, 1),
            _ => (0, 0)
        };
        for (int j = first; j < end; j++)
            if (i[j] == 0 || i[j] >= Bound || (!IsPartial && !Definitions.ContainsKey(i[j])))
                throw Invalid($"Unknown reference %{i[j]}.", i.Word, i.Op);
        if (i.Op is >= 87 and <= 99 || i.Op == 331)
        {
            int start = i.Op == 331 ? 2 : end + 1;
            for (int j = start; j < i.Count; j++)
                if (i[j] == 0 || i[j] >= Bound || !IsPartial && !Definitions.ContainsKey(i[j]))
                    throw Invalid("Invalid execution mode or image operand.", i.Word, i.Op);
        }
    }

    private uint ValueType(uint id, WordInstruction at)
    {
        if (!Definitions.TryGetValue(id, out var d) || Shape(d.Op).Result != 1 || d.Op == 54)
            throw Invalid($"Expected a typed value at %{id}.", at.Word, at.Op);
        return d[0];
    }

    private void ValidatePointer(WordInstruction at, uint id, uint expected)
    {
        var pointer = Definition(ValueType(id, at));
        if (pointer.Op != 32 || pointer[2] != expected)
            throw Invalid($"Incorrect pointer or pointee type at %{id}.", at.Word, at.Op);
    }

    private void ValidateTypeGraph(Dictionary<uint, WordInstruction> forward, CancellationToken token)
    {
        var done = new HashSet<uint>();
        var pending = new HashSet<uint>();
        var stack = new Stack<(uint Id, bool Finish)>();
        foreach (var (id, i) in Definitions)
        {
            if (i.Op is < 19 or > 33 || done.Contains(id)) continue;
            stack.Push((id, false));
            while (stack.TryPop(out var item))
            {
                token.ThrowIfCancellationRequested();
                if (done.Contains(item.Id)) continue;
                if (item.Finish) { done.Add(item.Id); pending.Remove(item.Id); continue; }
                var d = Definition(item.Id);
                if (d.Op is < 19 or > 33 || !pending.Add(item.Id))
                    throw Invalid("Illegal recursive or invalid type.", d.Word, d.Op);
                stack.Push((item.Id, true));
                if (d.Op is 30 or 33)
                {
                    for (int k = 1; k < d.Count; k++)
                        if (!forward.ContainsKey(d[k]) || d.Op != 30)
                            stack.Push((d[k], false));
                }
                else if (d.Op is 23 or 24 or 25 or 27 or 28 or 29 or 32)
                    stack.Push((d[d.Op == 32 ? 2 : 1], false));
            }
        }
    }

    private void ValidateBlocks(ShaderFunction function, CancellationToken token)
    {
        var labels = new HashSet<uint>();
        var edges = new Dictionary<uint, HashSet<uint>>();
        var phis = new List<(uint, WordInstruction)>();
        uint block = 0;
        bool terminated = false;
        var declaration = function.Instructions[0];
        var signature = Definition(declaration[3]);
        int parameter = 2;
        void Edge(uint target)
        {
            if (!edges.TryGetValue(target, out var preds)) edges.Add(target, preds = []);
            preds.Add(block);
        }
        foreach (var i in function.Instructions)
        {
            token.ThrowIfCancellationRequested();
            if (i.Op is 54 or 8 or 317 or 0) continue;
            if (i.Op == 55)
            {
                if (block != 0 || parameter >= signature.Count || i[0] != signature[parameter++])
                    throw Invalid("Incorrect function parameters.", i.Word, i.Op);
                continue;
            }
            if (i.Op is 248 or 56)
            {
                if (block != 0 && !terminated && !IsPartial)
                    throw Invalid("Missing block terminator.", i.Word, i.Op);
                if (i.Op == 248) { block = i[0]; labels.Add(block); terminated = false; }
                continue;
            }
            if (block == 0 || terminated) throw Invalid("Instruction outside live block.", i.Word, i.Op);
            if (i.Op == 245) phis.Add((block, i));
            if (i.Op is >= 249 and <= 255 or 4416) terminated = true;
            if (i.Op == 253 && Definition(declaration[0]).Op != 19 ||
                i.Op == 254 && !IsPartial && ValueType(i[0], i) != declaration[0])
                throw Invalid("Incorrect function return type.", i.Word, i.Op);
            if (i.Op == 249) Edge(i[0]);
            if (i.Op == 250) { Edge(i[1]); Edge(i[2]); }
            if (i.Op == 251)
            {
                Edge(i[1]);
                var selector = Definition(i[0]);
                var type = Definition(selector[0]);
                if (type.Op != 21) throw Invalid("Non-integer switch selector.", i.Word, i.Op);
                int stride = type[1] > 32 ? 3 : 2;
                if ((i.Count - 2) % stride != 0) throw Invalid("Incomplete switch case.", i.Word, i.Op);
                for (int j = 1 + stride; j < i.Count; j += stride) Edge(i[j]);
            }
        }
        if (parameter != signature.Count || edges.Keys.Any(id => !labels.Contains(id)) || block == 0 && Entries.Any(e => e.Function == function.Id))
            throw Invalid("Missing block in function.", function.Instructions[0].Word, 54);
        foreach (var (label, phi) in phis)
        {
            if (!edges.TryGetValue(label, out var preds) || preds.Count * 2 != phi.Count - 2)
                throw Invalid("Wrong number of Phi parents.", phi.Word, phi.Op);
            var seen = new HashSet<uint>();
            for (int j = 3; j < phi.Count; j += 2)
                if (!preds.Contains(phi[j]) || !seen.Add(phi[j]))
                    throw Invalid("Phi parent is not a unique predecessor.", phi.Word, phi.Op);
        }
    }
}
