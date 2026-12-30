using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    private readonly HashSet<uint> writtenStructures = [];
    // IDs have module scope. GL uniforms and block names share a program-wide
    // namespace even when shader objects were compiled independently.
    private string StagePrefix => IsGl ? $"{Stage}_" : "";

    private string Structure(WordInstruction root)
    {
        var pending = new Stack<(WordInstruction Type, bool Ready)>();
        pending.Push((root, false));
        while (pending.TryPop(out var node))
        {
            cancellation.ThrowIfCancellationRequested();
            var d = node.Type;
            if (writtenStructures.Contains(d[0])) continue;
            if (!node.Ready)
            {
                pending.Push((d, true));
                for (int i = 1; i < d.Count; i++)
                {
                    var field = Def(d[i]);
                    while (field.Op == 28)
                        field = Def(field[1]);
                    if (field.Op == 30)
                        pending.Push((field, false));
                }
                continue;
            }
            writtenStructures.Add(d[0]);
            types.AppendLine($"struct Data{d[0]} {{");
            for (int i = 1; i < d.Count; i++)
                types.Append("    ").Append(Declaration(d[i], $"m{i - 1}")).AppendLine(";");
            types.AppendLine("};");
        }
        return $"Data{root[0]}";
    }

    private ShaderBinding Slot(ShaderResource resource, string register)
    {
        foreach (var binding in bindings)
            if (binding.Id == resource.Id && binding.Register == register)
                return binding;
        throw Unsupported(Def(resource.Id), $"Missing register {register} for %{resource.Id}");
    }

    private void WriteResources()
    {
        foreach (var resource in Signature.Resources)
        {
            cancellation.ThrowIfCancellationRequested();
            if (resource.Usage == ShaderUsage.Declared)
                continue;
            if (IsEs300 && resource.Kind is ResourceKind.StorageBuffer or ResourceKind.StorageImage or ResourceKind.Shared)
                throw Unsupported(Def(resource.Id), $"{resource.Kind} in GLSL ES 3.00");
            string name = names[resource.Id] = $"{StagePrefix}r{resource.Id}";
            switch (resource.Kind)
            {
                case ResourceKind.UniformBuffer or ResourceKind.PushConstant or ResourceKind.StorageBuffer:
                    Buffer(resource, name);
                    break;
                case ResourceKind.Shared when Stage == SpirvStage.Compute:
                    Shared(resource, name);
                    break;
                case ResourceKind.Image or ResourceKind.Combined or ResourceKind.Sampler or ResourceKind.StorageImage:
                    Texture(resource, name);
                    break;
                default:
                    throw Unsupported(Def(resource.Id), $"Resource {resource.Kind}");
            }
        }
        if (IsGl)
            CombineTextures();
        foreach (var d in query.Program.Instructions)
        {
            if (d.Op != 59 || d[2] != 6) continue;
            var type = Def(d[0])[2];
            var name = names[d[1]] = $"private{d[1]}";
            var declaration = Declaration(type, name);
            if (d.Count == 4)
                declaration += " = " + Value(d[3]);
            if (IsMetal)
            {
                localDeclarations.Add(declaration + ";");
                HelperParameter($"thread {Type(type)}&", name);
            }
            else
                Line((IsHlsl ? "static " : "") + declaration + ";");
        }
    }

    private void Shared(ShaderResource resource, string name)
    {
        var declaration = Declaration(resource.TypeId, name);
        if (IsMetal)
        {
            localDeclarations.Add("threadgroup " + declaration + ";");
            var type = Def(resource.TypeId);
            string parameter = type.Op == 28 ? $"{Type(type[1])}*" : $"{Type(resource.TypeId)}&";
            HelperParameter($"threadgroup {parameter}", name);
        }
        else
            Line($"{(IsGl ? "shared" : "groupshared")} {declaration};");
    }

    // GLSL 4.50 §7.6.2, D3D11 constant-buffer packing, MSL 2.3 §2.2 and §2.3.
    private void Buffer(ShaderResource resource, string name)
    {
        var layout = resource.Layout ?? throw Unsupported(Def(resource.Id), "Unresolved buffer layout");
        var type = Def(resource.TypeId);
        if (type.Op != 30 || layout.Fields.Length + 1 != type.Count)
            throw Unsupported(type, "Buffer descriptor array or incomplete member layout");
        bool storage = resource.Kind == ResourceKind.StorageBuffer;
        if (IsGl)
        {
            var slot = Slot(resource, storage ? "storage" : "uniform");
            string qualifier = storage ? "std430" : "std140";
            string access = storage && resource.Access == ShaderAccess.Read ? "readonly " : "";
            string binding = IsEs300 ? "" : $", binding = {slot.Slot}";
            Open($"layout({qualifier}{binding}) {access}{(storage ? "buffer" : "uniform")} {StagePrefix}Block{resource.Id}");
            WriteFields(resource, layout);
            Close($" {name};");
            return;
        }
        if (storage && layout.Fields.Length == 1 && Def(layout.Fields[0].TypeId).Op is 28 or 29)
        {
            FlatStorage(resource, name, layout.Fields[0]);
            return;
        }
        if (IsHlsl && !storage)
        {
            Open($"cbuffer Block{resource.Id} : register(b{Slot(resource, "b").Slot})");
            WriteFields(resource, layout);
            Close(";");
            return;
        }
        if (!IsMetal || layout.End == null)
            throw Unsupported(type, "Storage block with non-array members or variable tail");
        WriteFields(resource, layout);
        string address = storage ? (resource.Access == ShaderAccess.Read ? "const device" : "device") : "constant";
        Parameter($"{address} {Type(type[0])}&", name, $"[[buffer({Slot(resource, "buffer").Slot})]]");
    }

    private void FlatStorage(ShaderResource resource, string name, BufferField field)
    {
        var type = Def(field.TypeId);
        uint element = type[1];
        var shape = Natural(element, false, field);
        if (field.Offset != 0 || field.ArrayStride != Align(shape.Size, shape.Alignment))
            throw Unsupported(type, "Storage array with explicit padding or nonzero offset");
        bool read = resource.Access == ShaderAccess.Read;
        if (IsHlsl)
        {
            var register = read ? "t" : "u";
            var slot = Slot(resource, register);
            Line($"{(read ? "" : "RW")}StructuredBuffer<{Type(element)}> {name} : register({register}{slot.Slot});");
        }
        else
            Parameter($"{(read ? "const " : "")}device {Type(element)}*", name, $"[[buffer({Slot(resource, "buffer").Slot})]]");
        members.Add((resource.Id, field.Member), name);
    }

    private void WriteFields(ShaderResource resource, BufferShape layout)
    {
        ulong cursor = 0;
        bool uniform = resource.Kind != ResourceKind.StorageBuffer;
        foreach (var field in layout.Fields)
        {
            var type = Def(field.TypeId);
            bool runtime = type.Op == 29;
            var native = Natural(field.TypeId, uniform, field);
            ulong offset = Align(cursor, native.Alignment);
            if (field.Offset % native.Alignment != 0 || field.Offset < cursor ||
                ((IsEs || IsMetal) && field.Offset != offset))
                throw Unsupported(type, "Target buffer member alignment");
            string name = $"m{field.Member}";
            string declaration = runtime ? $"{Type(type[1])} {name}[]" : Declaration(field.TypeId, name);
            if (IsGl)
            {
                var clauses = new List<string>();
                // std430 already places an unsized tail at the aligned cursor. Some
                // compilers reject the redundant member qualifier on that array.
                if (!IsEs && (!runtime || field.Offset != offset))
                    clauses.Add($"offset = {field.Offset}");
                if (field.RowMajor) clauses.Add("row_major");
                string qualifiers = clauses.Count == 0 ? "" : $"layout({string.Join(", ", clauses)}) ";
                Line(qualifiers + declaration + ";");
            }
            else if (IsHlsl)
            {
                string prefix = field.MatrixStride.HasValue ? field.RowMajor ? "column_major " : "row_major " : "";
                string symbol = $"r{resource.Id}_{name}";
                members.Add((resource.Id, field.Member), symbol);
                ulong component = field.Offset % 16 / 4;
                string pack = component == 0 ? "" : "." + "xyzw"[(int)component];
                if (component != 0 && native.Size > 16 - component * 4)
                    throw Unsupported(type, "cbuffer vector crossing a register");
                Line($"{prefix}{Declaration(field.TypeId, symbol)} : packoffset(c{field.Offset / 16}{pack});");
            }
            cursor = checked(field.Offset + native.Size);
        }
    }

    private static ulong Align(ulong size, ulong alignment)
        => checked((size + alignment - 1) / alignment * alignment);

    private (ulong Size, ulong Alignment) Natural(uint id, bool uniform, BufferField field)
    {
        var type = Def(id);
        bool register = uniform && !IsMetal;
        if (type.Op is 21 or 22 && type[1] == 32)
            return (4, 4);
        if (type.Op == 23 && Def(type[1]).Op is 21 or 22 && Def(type[1])[1] == 32)
        {
            ulong alignment = IsHlsl ? 4UL : type[2] == 2 ? 8UL : 16UL;
            return (IsMetal ? alignment : type[2] * 4UL, alignment);
        }
        if (type.Op == 24)
        {
            if (IsHlsl && !uniform)
                throw Unsupported(type, "Matrix stride and orientation in a structured buffer");
            if (field.RowMajor && IsMetal)
                throw Unsupported(type, "Row-major Metal matrix");
            uint width = field.RowMajor ? type[2] : Def(type[1])[2];
            ulong stride = register || width > 2 ? 16UL : 8UL;
            if (field.MatrixStride != stride)
                throw Unsupported(type, "Matrix stride");
            return (stride * (field.RowMajor ? Def(type[1])[2] : type[2]), stride);
        }
        if (type.Op is 28 or 29)
        {
            if (Def(type[1]).Op is 28 or 29)
                throw Unsupported(type, "Nested array strides");
            var element = Natural(type[1], uniform, field);
            var alignment = register ? Math.Max(16UL, element.Alignment) : element.Alignment;
            var stride = Align(element.Size, alignment);
            if (field.ArrayStride != stride)
                throw Unsupported(type, "Array stride");
            return (type.Op == 29 ? 0 : checked(stride * query.Constant(type[2])), alignment);
        }
        if (type.Op == 30)
            return NaturalStructure(type, uniform, field);
        throw Unsupported(type, "Buffer member type");
    }

    private (ulong, ulong) NaturalStructure(WordInstruction type, bool uniform, BufferField field)
    {
        if (field.Members.Length != type.Count - 1 || IsHlsl && uniform)
            throw Unsupported(type, "Nested structure layout");
        ulong size = 0, alignment = uniform && IsGl ? 16UL : 1UL;
        foreach (var child in field.Members)
        {
            var childType = Def(child.TypeId);
            if (childType.Op == 30 || childType.Op == 28 && Def(childType[1]).Op == 30 || child.RowMajor)
                throw Unsupported(childType, "Nested block alignment");
            var shape = Natural(child.TypeId, uniform, child);
            if (child.Offset != Align(size, shape.Alignment))
                throw Unsupported(childType, "Structure member padding");
            size = checked(child.Offset + shape.Size);
            alignment = Math.Max(alignment, shape.Alignment);
        }
        return (Align(size, alignment), alignment);
    }
}
