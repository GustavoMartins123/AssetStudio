using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Shaders.SpirV;

// SPIR-V 1.6 §§2.10, 3.42.7. Values are kept as bit patterns, including NaN payloads.
internal sealed partial class ShaderQuery
{
    private (FrozenDictionary<uint, ulong>, FrozenDictionary<uint, ulong>) Evaluate(
        IReadOnlyDictionary<uint, ulong>? overrides, CancellationToken token)
    {
        var values = new Dictionary<uint, ulong>();
        var specs = new Dictionary<uint, ulong>();
        var needed = Program.Entries.Length > 1 ? EntryDependencies(token) : null;
        foreach (var i in Program.Instructions)
        {
            token.ThrowIfCancellationRequested();
            if (i.Op is not (41 or 42 or 43 or 46 or 48 or 49 or 50 or 52)) continue;
            if (i.Op is 48 or 49 or 50 or 52 && needed != null && !needed.Contains(i[1])) continue;
            var type = Program.Definition(i[0]);
            if (type.Op is not (20 or 21 or 22)) continue;
            int width = type.Op == 20 ? 1 : checked((int)type[1]);
            if (width > 64) continue;
            ulong mask = width == 64 ? ulong.MaxValue : (1UL << width) - 1;
            ulong bits = i.Op switch
            {
                41 or 48 => 1UL,
                43 or 50 => i[2] | (width > 32 ? (ulong)i[3] << 32 : 0),
                52 => EvaluateExpression(i, values) & mask,
                _ => 0
            };
            if (i.Op is 48 or 49 or 50 && Program.Decoration(i[1], 1) is { } spec)
            {
                if (overrides != null && overrides.TryGetValue(spec, out var replacement))
                {
                    if ((replacement & ~mask) != 0)
                        throw new ShaderFault(ShaderStatus.Invalid, $"Value exceeds width of SpecId {spec}.", i);
                    bits = replacement;
                }
                if (!specs.TryAdd(spec, bits))
                    throw new ShaderFault(ShaderStatus.Invalid, $"Duplicate SpecId {spec}.", i);
            }
            values.Add(i[1], bits & mask);
        }
        if (overrides != null)
            foreach (var id in overrides.Keys)
                if (!specs.ContainsKey(id)) throw new ShaderFault(ShaderStatus.Invalid, $"Unknown SpecId {id}.");
        return (values.ToFrozenDictionary(), specs.ToFrozenDictionary());
    }

    private HashSet<uint> EntryDependencies(CancellationToken token)
    {
        var required = new HashSet<uint>();
        var work = new Stack<uint>();
        void Add(uint id)
        {
            if (Program.Definitions.ContainsKey(id) && required.Add(id)) work.Push(id);
        }
        foreach (var id in Entry.Interfaces) Add(id);
        foreach (var i in Program.Instructions)
        {
            if (i.Op == 331 && i[0] == Entry.Function)
                for (int n = 2; n < i.Count; n++) Add(i[n]);
            if (Entry.Stage == SpirvStage.Compute && i.Op is 44 or 51 && Program.Decoration(i[1], 11) == 25)
                Add(i[1]);
        }
        foreach (var f in Functions)
        foreach (var i in f.Instructions)
        {
            token.ThrowIfCancellationRequested();
            if (i.Op is 0 or 8 or 54 or 56 or 248 or 317) continue;
            int end = i.Op switch
            {
                61 or 81 => 3, 62 => 2, 79 or 82 => 4, 246 or 250 => 2, 247 or 251 => 1, _ => i.Count
            };
            int literal = i.Op switch
            {
                12 or 99 => 3, 59 => 2,
                89 or 90 or 93 or 94 or 96 or 97 => 5,
                >= 87 and <= 98 => 4, _ => -1
            };
            for (int n = 0; n < end; n++)
                if (n != literal) Add(i[n]);
        }
        while (work.TryPop(out uint id))
        {
            token.ThrowIfCancellationRequested();
            var d = Program.Definition(id);
            switch (d.Op)
            {
                case 59:
                    Add(d[0]);
                    if (d.Count == 4) Add(d[3]);
                    break;
                case 32: Add(d[2]); break;
                case 28: Add(d[1]); Add(d[2]); break;
                case 29: Add(d[1]); break;
                case 52 when d[2] == 81:
                    if (d.Count > 3) Add(d[3]);
                    break;
                case 30 or 44 or 51 or 52:
                    int start = d.Op switch { 30 => 1, 52 => 3, _ => 2 };
                    for (int n = start; n < d.Count; n++) Add(d[n]);
                    break;
            }
        }
        return required;
    }

    private ulong EvaluateExpression(WordInstruction i, Dictionary<uint, ulong> scalars)
    {
        ulong Get(int index)
        {
            if (index >= i.Count || !scalars.TryGetValue(i[index], out var x))
                throw new ShaderFault(ShaderStatus.Invalid, "Unresolved specialization operand.", i);
            return x;
        }
        if (i[2] == 81)
        {
            if (i.Count < 5) throw new ShaderFault(ShaderStatus.Invalid, "Incomplete composite access.", i);
            uint id = i[3];
            for (int k = 4; k < i.Count; k++)
            {
                var aggregate = Program.Definition(id);
                if (aggregate.Op is not (44 or 51) || i[k] >= aggregate.Count - 2)
                    throw new ShaderFault(ShaderStatus.Invalid, "Composite index out of range.", i);
                id = aggregate[(int)i[k] + 2];
            }
            if (scalars.TryGetValue(id, out var result)) return result;
            throw new ShaderFault(ShaderStatus.Unsupported, "Non-scalar specialization result.", i);
        }
        var a = Get(3);
        var source = Program.Definition(Program.Definition(i[3])[0]);
        int width = source.Op == 20 ? 1 : checked((int)source[1]);
        long Signed(ulong value) => (long)(value << (64 - width)) >> (64 - width);
        if (i[2] is 113 or 114 or 124 or 126 or 168 or 200)
            return i[2] switch { 114 => (ulong)Signed(a), 126 => 0UL - a, 168 => a == 0 ? 1UL : 0UL, 200 => ~a, _ => a };
        ulong b = Get(4);
        if (i[2] == 169)
        {
            ulong alternative = Get(5);
            return a != 0 ? b : alternative;
        }
        if ((i[2] is 134 or 135 or 137 or 138 or 139 && b == 0) || (i[2] is 194 or 195 or 196 && b >= (ulong)width))
            throw new ShaderFault(ShaderStatus.Invalid, "Undefined specialization division or shift.", i);
        ulong Bool(bool x) => x ? 1UL : 0UL;
        return i[2] switch
        {
            128 => a + b, 130 => a - b, 132 => a * b, 134 => a / b, 135 => (ulong)(Signed(a) / Signed(b)),
            137 => a % b, 138 => (ulong)(Signed(a) % Signed(b)), 139 => (ulong)Modulo(Signed(a), Signed(b)),
            164 or 170 => Bool(a == b), 165 or 171 => Bool(a != b), 166 => a | b, 167 => a & b,
            172 => Bool(a > b), 173 => Bool(Signed(a) > Signed(b)),
            174 => Bool(a >= b), 175 => Bool(Signed(a) >= Signed(b)), 176 => Bool(a < b),
            177 => Bool(Signed(a) < Signed(b)), 178 => Bool(a <= b), 179 => Bool(Signed(a) <= Signed(b)),
            194 => a >> (int)b, 195 => (ulong)(Signed(a) >> (int)b), 196 => a << (int)b,
            197 => a | b, 198 => a ^ b, 199 => a & b,
            _ => throw new ShaderFault(ShaderStatus.Unsupported, $"Specialization operation {i[2]} is unsupported.", i)
        };

        static long Modulo(long left, long right)
        {
            long r = left % right;
            return r != 0 && (r < 0) != (right < 0) ? r + right : r;
        }
    }

    private ulong ArrayLength(WordInstruction array)
    {
        ulong length = Constant(array[2]);
        var t = Program.Definition(Program.Definition(array[2])[0]);
        if (t.Op != 21 || length == 0 || t[2] != 0 && (length >> ((int)t[1] - 1)) != 0)
            throw new ShaderFault(ShaderStatus.Invalid, "Array length must be a positive integer.", array);
        return length;
    }
}
