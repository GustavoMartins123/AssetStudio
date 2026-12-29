using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    private readonly HashSet<string> unsignedSemantics = [];

    // SPIR-V 1.6 §3.42, functions, memory, composite and object instructions.
    private void Statement(WordInstruction d)
    {
        switch (d.Op)
        {
            case 57:
                Call(d);
                return;
            case 59:
                if (d.Count == 4)
                    Line($"{Value(d[1])} = {Value(d[3])};");
                return;
            case 61:
                if (d.Count > 3 && d[3] != 0)
                    throw Unsupported(d, "Load memory operands");
                if (Def(d[0]).Op is 25 or 26 or 27)
                {
                    Alias(d);
                    return;
                }
                break;
            case 62:
                if (d.Count > 2 && d[2] != 0)
                    throw Unsupported(d, "Store memory operands");
                string destination = Value(d[0]);
                string stored = Value(d[1]);
                if (unsignedSemantics.Contains(destination))
                    stored = $"asuint({stored})";
                Line($"{destination} = {stored};");
                return;
            case 63 when d.Count == 2:
                Line($"{Value(d[0])} = {Value(d[1])};");
                return;
            case 65 or 66:
                aliases[d[1]] = Access(d, true);
                return;
            case 78:
                Line($"{Value(d[1])} = {Value(d[2])};");
                Line($"{Value(d[1])}[{Value(d[4])}] = {Value(d[3])};");
                return;
            case 82:
                Line($"{Value(d[1])} = {Value(d[3])};");
                Line($"{Access(d, false)} = {Value(d[2])};");
                return;
            case 83 when Def(d[0]).Op is 25 or 26 or 27 or 32:
                Alias(d);
                return;
            case 86:
                Pair(d);
                return;
            case 99:
                ImageStore(d);
                return;
            case 100:
                aliases[d[1]] = pairs.TryGetValue(d[2], out var pair) ? pair.Image : Value(d[2]);
                return;
            case 218 or 219 when Stage == SpirvStage.Geometry && target == ShaderTarget.Glsl:
                Line(d.Op == 218 ? "EmitVertex();" : "EndPrimitive();");
                return;
            case 224 or 225:
                Barrier(d);
                return;
            case >= 227 and <= 242:
                Atomic(d);
                return;
        }

        string expression = d.Op switch
        {
            12 => Extended(d),
            61 when unsignedSemantics.Contains(Value(d[2])) => $"asint({Value(d[2])})",
            61 or 83 => Value(d[2]),
            77 => $"{Value(d[2])}[{Value(d[3])}]",
            79 => Shuffle(d),
            80 when Def(d[0]).Op is 23 or 24 => Construct(d[0], Arguments(d, 2)),
            81 => Access(d, false),
            84 => $"transpose({Value(d[2])})",
            87 or 88 or 89 or 90 or 95 or 98 or 103 or 104 or 107 => ImageRead(d),
            >= 109 and <= 215 => Expression(d),
            >= 333 and <= 338 => Subgroup(d),
            _ => throw Unsupported(d, "Instruction")
        };
        Line($"{Value(d[1])} = {expression};");
    }

    // SPIR-V 1.3 Group Non-Uniform Instructions and GL_KHR_shader_subgroup.
    private string Subgroup(WordInstruction d)
    {
        if (target != ShaderTarget.Glsl || query.Constant(d[2]) != 3)
            throw Unsupported(d, "Subgroup operation or execution scope");
        RequireExtension("GL_KHR_shader_subgroup_basic");
        if (d.Op == 333)
            return "subgroupElect()";
        string value = Value(d[3]);
        if (d.Op <= 336)
        {
            RequireExtension("GL_KHR_shader_subgroup_vote");
            string vote = d.Op switch { 334 => "All", 335 => "Any", _ => "AllEqual" };
            return $"subgroup{vote}({value})";
        }
        RequireExtension("GL_KHR_shader_subgroup_ballot");
        if (d.Op == 338)
            return $"subgroupBroadcastFirst({value})";
        if (!query.Constants.ContainsKey(d[4]))
            throw Unsupported(d, "Nonconstant broadcast lane");
        return $"subgroupBroadcast({value}, uint({Value(d[4])}))";
    }

    private void Alias(WordInstruction d)
    {
        aliases[d[1]] = Value(d[2]);
        if (pairs.TryGetValue(d[2], out var pair))
            pairs[d[1]] = pair;
    }

    private void Call(WordInstruction d)
    {
        if (!names.TryGetValue(d[2], out var function) || d[2] == query.Entry.Function)
            throw Invalid(d, "Recursive or unresolved function call.");
        var args = new List<string>();
        for (int i = 3; i < d.Count; ++i)
            args.Add(Value(d[i]));
        args.AddRange(helperArguments);
        if (outputHelpers.Contains(d[2])) args.Add("shaderOut");
        string result = Def(d[0]).Op == 19 ? "" : $"{Value(d[1])} = ";
        Line($"{result}{function}({string.Join(", ", args)});");
    }

    private string Access(WordInstruction d, bool pointer)
    {
        uint root = d.Op == 82 ? d[1] : d[2];
        var rootType = Def(Def(root)[0]);
        var type = pointer ? Def(rootType[2]) : rootType;
        int start = d.Op == 82 ? 4 : 3;
        string? expression = null;
        for (int i = start; i < d.Count; ++i)
        {
            if (type.Op == 30)
            {
                uint index = pointer ? checked((uint)query.Constant(d[i])) : d[i];
                if (index >= type.Count - 1)
                    throw Invalid(d, "Structure index out of bounds.");
                if (i == start + 1 && perVertexFields.TryGetValue((root, index), out var builtin))
                    expression = $"{expression}.{builtin}";
                else if (i == start && members.TryGetValue((root, index), out var member))
                    expression = member;
                else
                    expression = $"{expression ?? Value(root)}.m{index}";
                type = Def(type[checked((int)index + 1)]);
            }
            else if (type.Op is 23 or 24 or 28 or 29)
            {
                string subscript = pointer ? Value(d[i]) : d[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
                expression = $"{expression ?? Value(root)}[{subscript}]";
                if (i == start && pairs.TryGetValue(root, out var pair))
                    pairs[d[1]] = ($"{pair.Image}[{subscript}]", $"{pair.Sampler}[{subscript}]");
                type = Def(type[1]);
            }
            else
                throw Invalid(d, "Index into a scalar or unsupported type.");
        }
        if (pointer && type[0] != Def(d[0])[2] || d.Op == 81 && type[0] != d[0])
            throw Invalid(d, "Result type does not match the indexed element.");
        return expression ?? Value(root);
    }

    private string Shuffle(WordInstruction d)
    {
        var left = Def(Def(d[2])[0]);
        var right = Def(Def(d[3])[0]);
        var components = new string[d.Count - 4];
        for (int i = 4; i < d.Count; ++i)
        {
            var component = d[i];
            if (component >= left[2] + right[2])
                throw Unsupported(d, "Undefined shuffle component");
            components[i - 4] = component < left[2]
                ? $"{Value(d[2])}[{component}]"
                : $"{Value(d[3])}[{component - left[2]}]";
        }
        return Construct(d[0], string.Join(", ", components));
    }

    // SPIR-V 1.6 Memory Semantics and Scope, GLSL 4.50 §8.17, HLSL SM5 sync instruction.
    private void Barrier(WordInstruction d)
    {
        bool control = d.Op == 224;
        uint scope = checked((uint)query.Constant(d[control ? 1 : 0]));
        uint memory = checked((uint)query.Constant(d[control ? 2 : 1]));
        if (Stage != SpirvStage.Compute || scope != 2 || control && query.Constant(d[0]) != 2 ||
            memory is not (0x108 or 0x110 or 0) || (!control && memory == 0))
            throw Unsupported(d, "Memory or execution scope");
        if (IsGl)
        {
            if (memory != 0) Line("memoryBarrierShared();");
            if (control) Line("barrier();");
        }
        else if (IsHlsl)
            Line(control ? "GroupMemoryBarrierWithGroupSync();" : "GroupMemoryBarrier();");
        else if (control)
            Line(memory == 0 ? "threadgroup_barrier(mem_flags::mem_none);" : "threadgroup_barrier(mem_flags::mem_threadgroup);");
        else
            throw Unsupported(d, "Standalone Metal memory barrier");
    }

    private void Atomic(WordInstruction d)
    {
        if (Stage != SpirvStage.Compute || IsMetal || d.Op is 227 or 228 or 231 ||
            query.Constant(d[4]) != 0 || query.Constant(d[3]) is not (1 or 2))
            throw Unsupported(d, "Atomic memory scope, ordering, or operation");
        var pointer = Def(Def(d[2])[0]);
        var component = Def(pointer[2]);
        if (component.Op != 21 || component[1] != 32 || component[0] != d[0] ||
            d.Op is 236 or 238 && component[2] != 1 || d.Op is 237 or 239 && component[2] != 0)
            throw Unsupported(d, "Atomic component type, width or signedness");
        if (pointer[1] is not (2 or 4 or 12) || query.Constant(d[3]) == 2 && pointer[1] != 4)
            throw Unsupported(d, "Atomic storage class or scope");
        if (d.Op == 230)
        {
            if (query.Constant(d[5]) != 0)
                throw Unsupported(d, "Compare-exchange failure ordering");
            string operands = $"{Value(d[2])}, {Value(d[7])}, {Value(d[6])}";
            Line(IsGl ? $"{Value(d[1])} = atomicCompSwap({operands});"
                : $"InterlockedCompareExchange({operands}, {Value(d[1])});");
            return;
        }
        string name = d.Op switch
        {
            229 => "Exchange",
            232 or 233 or 234 or 235 => "Add",
            236 or 237 => "Min",
            238 or 239 => "Max",
            240 => "And",
            241 => "Or",
            242 => "Xor",
            _ => throw Unsupported(d, "Atomic instruction")
        };
        string arg = d.Op switch
        {
            232 => $"{Type(d[0])}(1)",
            233 => $"{Type(d[0])}(-1)",
            235 => $"-({Value(d[5])})",
            _ => Value(d[5])
        };
        string args = $"{Value(d[2])}, {arg}";
        if (IsGl)
            Line($"{Value(d[1])} = atomic{name}({args});");
        else
            Line($"Interlocked{name}({args}, {Value(d[1])});");
    }
}
