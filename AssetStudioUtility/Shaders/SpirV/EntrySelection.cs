using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SpirvProgram
{
    private ShaderResult<ShaderQuery> Resolve(string? name, SpirvStage? stage, IReadOnlyDictionary<uint, ulong>? overrides, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var matches = Entries.Where(e => (name == null || name == e.Name) && (stage == null || stage == e.Stage)).ToImmutableArray();
            if (matches.Length != 1)
                return new(new ShaderIssue(matches.IsEmpty ? ShaderStatus.Invalid : ShaderStatus.Ambiguous,
                    matches.IsEmpty ? "Entry point not found." : "Specify entry and execution model.",
                    Entry: name, Stage: stage, Candidates: matches.IsEmpty ? Entries : matches));
            return new(new ShaderQuery(this, matches[0], overrides, token));
        }
        catch (ShaderFault e) { return new(e.Issue with { Entry = name, Stage = stage, Operation = "selection" }); }
        catch (OperationCanceledException) { return new(new ShaderIssue(ShaderStatus.Cancelled, "Selection cancelled.", Entry: name, Stage: stage)); }
        catch (OverflowException) { return new(new ShaderIssue(ShaderStatus.Limit, "Specialized size cannot be represented.", Entry: name, Stage: stage)); }
    }

    internal void CheckComplete()
    {
        if (incomplete is { } i) throw new ShaderFault(ShaderStatus.Unsupported, "Module is available for partial inspection only.", i);
    }
}

internal sealed partial class ShaderQuery
{
    internal ShaderQuery(SpirvProgram program, ShaderEntry entry, IReadOnlyDictionary<uint, ulong>? overrides, CancellationToken token)
    {
        Program = program;
        Entry = entry;
        ShaderTiming.Mark("reflection.begin");
        Functions = CallOrder(token);
        ShaderTiming.Mark("specialization.begin");
        var (values, specs) = Evaluate(overrides, token);
        Constants = values;
        var modes = Program.Instructions.Where(i => i.Op is 16 or 331 && i[0] == entry.Function).ToImmutableArray();
        var group = Workgroup(modes);
        ShaderTiming.Mark("specialization.end");
        var memberUses = new Dictionary<uint, HashSet<uint>?>();
        var used = ReferencedVariables(memberUses, token);
        var inputs = ImmutableArray.CreateBuilder<ShaderVariable>();
        var outputs = ImmutableArray.CreateBuilder<ShaderVariable>();
        var resources = ImmutableArray.CreateBuilder<ShaderResource>();
        var ids = entry.Interfaces.ToHashSet();
        foreach (var i in Program.Instructions)
        {
            if (i.Op != 59 || i[2] == 7) continue;
            token.ThrowIfCancellationRequested();
            uint id = i[1], storage = i[2], typeId = Program.Definition(i[0])[2];
            var usage = used.Contains(id) ? ShaderUsage.Used : Program.IsPartial ? ShaderUsage.Possible : ShaderUsage.Declared;
            if (storage is 1 or 3)
            {
                if (!ids.Contains(id))
                {
                    if (usage == ShaderUsage.Used)
                        throw new ShaderFault(ShaderStatus.Invalid, "Active interface variable missing from OpEntryPoint.", i);
                    continue;
                }
                AddVariable(storage == 1 ? inputs : outputs, id, typeId, usage, memberUses.GetValueOrDefault(id));
            }
            else if (storage is 0 or 2 or 4 or 9 or 12)
                resources.Add(DescribeResource(id, typeId, storage, usage, token));
        }
        Interface = new(entry, inputs.ToImmutable(), outputs.ToImmutable(), resources.ToImmutable(), group, specs, modes);
        ShaderTiming.Mark("reflection.end");
    }

    private ImmutableArray<ShaderFunction> CallOrder(CancellationToken token)
    {
        var done = new HashSet<uint>();
        var open = new HashSet<uint>();
        var stack = new Stack<(uint Function, bool Finish)>();
        var ordered = ImmutableArray.CreateBuilder<ShaderFunction>();
        stack.Push((Entry.Function, false));
        while (stack.TryPop(out var f))
        {
            token.ThrowIfCancellationRequested();
            if (done.Contains(f.Function)) continue;
            var function = Program.Functions[f.Function];
            if (f.Finish)
            {
                ordered.Add(function);
                done.Add(f.Function);
                open.Remove(f.Function);
                continue;
            }
            if (!open.Add(f.Function))
                throw new ShaderFault(ShaderStatus.Invalid, "Recursive call graph.", function.Instructions[0]);
            stack.Push((f.Function, true));
            foreach (var i in function.Instructions)
                if (i.Op == 57) stack.Push((i[2], false));
        }
        return ordered.ToImmutable();
    }

    private HashSet<uint> ReferencedVariables(Dictionary<uint, HashSet<uint>?> memberUses, CancellationToken token)
    {
        var used = new HashSet<uint>();
        foreach (var f in Functions)
        foreach (var i in f.Instructions)
        {
            token.ThrowIfCancellationRequested();
            (int at, int end) = i.Op switch
            {
                57 => (3, i.Count), 59 => (3, i.Count),
                61 or 65 or 66 or 67 or 68 or 70 or 83 or 227 or >= 229 and <= 242 => (2, 3),
                62 or 63 or 64 => (0, 2), 228 or 254 => (0, 1),
                169 => (3, 5), 245 => (2, i.Count), _ => (0, 0)
            };
            for (int k = at; k < end; k += i.Op == 245 ? 2 : 1)
            {
                if (!Program.Definitions.TryGetValue(i[k], out var d) || d.Op != 59) continue;
                uint variable = i[k];
                used.Add(variable);
                if (d[2] is not (1 or 3) || Program.Definition(Program.Definition(d[0])[2]).Op != 30) continue;
                if (i.Op is 65 or 66 && i.Count >= 4 && Constants.TryGetValue(i[3], out ulong member))
                {
                    if (!memberUses.TryGetValue(variable, out var members)) memberUses[variable] = members = [];
                    members?.Add(checked((uint)member));
                }
                else memberUses[variable] = null;
            }
        }
        return used;
    }

    private void AddVariable(ImmutableArray<ShaderVariable>.Builder variables, uint id, uint type, ShaderUsage usage, HashSet<uint>? members)
    {
        var root = Program.Definition(type);
        if (root.Op == 30)
        {
            for (int k = 1; k < root.Count; k++) Add(root[k], (uint)(k - 1));
        }
        else Add(type, null);

        void Add(uint field, uint? member)
        {
            uint? D(uint code) => Program.Decoration(member.HasValue ? type : id, code, member);
            var t = Program.Definition(field);
            while (t.Op is 28 or 29) t = Program.Definition(t[1]);
            if (t.Op == 24) t = Program.Definition(t[1]);
            int components = t.Op == 23 ? (int)t[2] : 1;
            if (t.Op == 23) t = Program.Definition(t[1]);
            string scalar = t.Op switch { 20 => "bool", 21 => t[2] == 0 ? "uint" : "int", 22 => "float", _ => "aggregate" };
            var name = member is uint m ? Program.MemberName(type, m) : Program.Names.GetValueOrDefault(id);
            int width = t.Op is 21 or 22 ? checked((int)t[1]) : t.Op == 20 ? 1 : 0;
            string interpolation = D(14) != null ? "flat" : D(13) != null ? "noperspective" : "smooth";
            string? sampling = D(16) != null ? "centroid" : D(17) != null ? "sample" : null;
            if (sampling != null) interpolation = interpolation == "smooth" ? sampling : sampling + " " + interpolation;
            var use = member is uint index && members != null && !members.Contains(index) ? ShaderUsage.Declared : usage;
            variables.Add(new(id, field, name, D(30), D(31), D(32), D(11), scalar, width, components, use, interpolation, member));
        }
    }

    private ImmutableArray<uint> Workgroup(ImmutableArray<WordInstruction> modes)
    {
        // SPIR-V 1.6 BuiltIn WorkgroupSize takes precedence over the execution mode.
        if (Entry.Stage == SpirvStage.Compute)
        {
            WordInstruction? size = null;
            foreach (var d in Program.Instructions)
            {
                if (d.Op is not (44 or 51) || Program.Decoration(d[1], 11) != 25) continue;
                if (size.HasValue)
                    throw new ShaderFault(ShaderStatus.Invalid, "Multiple WorkgroupSize constants.", d);
                size = d;
            }
            if (size is { } vector)
            {
                var type = Program.Definition(vector[0]);
                if (vector.Count != 5 || type.Op != 23 || type[2] != 3 ||
                    Program.Definition(type[1]) is not { Op: 21 } scalar || scalar[1] != 32)
                    throw new ShaderFault(ShaderStatus.Invalid, "WorkgroupSize requires three 32-bit integers.", vector);
                uint Lane(int position)
                {
                    var component = Program.Definition(vector[position]);
                    uint value = checked((uint)Constant(vector[position]));
                    if (component[0] != type[1] || value == 0 || (scalar[2] != 0 && value > int.MaxValue))
                        throw new ShaderFault(ShaderStatus.Invalid, "Invalid WorkgroupSize component.", component);
                    return value;
                }
                return ImmutableArray.Create(Lane(2), Lane(3), Lane(4));
            }
        }
        foreach (var m in modes)
        {
            if (m[1] is not (17 or 38)) continue;
            if (m.Count != 5 || (m.Op == 331) != (m[1] == 38))
                throw new ShaderFault(ShaderStatus.Invalid, "Malformed LocalSize mode.", m);
            uint Dimension(int n) => m.Op == 331 ? checked((uint)Constant(m[n])) : m[n];
            var group = ImmutableArray.Create(Dimension(2), Dimension(3), Dimension(4));
            if (group.Contains(0u)) throw new ShaderFault(ShaderStatus.Invalid, "Zero workgroup dimension.", m);
            return group;
        }
        return [];
    }

    private ShaderResult<GeneratedShader> Translate(ShaderTarget target, CancellationToken cancellation,
        GlslEsProfile esProfile = GlslEsProfile.Es310)
    {
        ShaderResult<GeneratedShader> Failure(ShaderIssue issue) =>
            new(issue with { Entry = Entry.Name, Stage = Entry.Stage, Target = target, Operation = "emission" });
        try
        {
            cancellation.ThrowIfCancellationRequested();
            Program.CheckComplete();
            return new(SourceWriter.Write(this, target, cancellation, esProfile));
        }
        catch (ShaderFault fault) { return Failure(fault.Issue); }
        catch (OperationCanceledException) { return Failure(new(ShaderStatus.Cancelled, "Generation cancelled.")); }
        catch (OverflowException) { return Failure(new(ShaderStatus.Limit, "Target representation overflow.")); }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or InvalidOperationException or KeyNotFoundException)
        { return Failure(new(ShaderStatus.Emission, e.Message)); }
    }
}
