using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace AssetStudio.Avalonia.Services;

// Recognizes a managed controller that selects the nearest target and enables the roots at that index.
// Field names come from the instructions that read them. Player scripts are never invoked.
internal sealed record Scene3DLightGroupLayout(string Origin, string Groups, string Target, string Roots)
{
    internal static Scene3DLightGroupLayout? Read(TypeDefinition type)
    {
        if (!type.Fields.Any(f => f.FieldType.FullName == "UnityEngine.Transform") ||
            !type.Fields.Any(f => ListElement(f.FieldType) != null))
            return null;

        foreach (var select in type.Methods.Where(m => m.HasBody && !m.IsStatic && !m.HasParameters &&
                                                       m.ReturnType.MetadataType == MetadataType.Int32))
        {
            var code = select.Body.Instructions;
            var positions = code.Where(i => i.OpCode == OpCodes.Ldfld &&
                    Calls(i.Next, "UnityEngine.Transform", "get_position"))
                .Select(i => (FieldReference)i.Operand).DistinctBy(f => f.FullName).ToArray();
            if (positions.Length != 2) continue;
            var origin = positions.FirstOrDefault(f => f.DeclaringType.FullName == type.FullName);
            var target = positions.FirstOrDefault(f => f.DeclaringType.FullName != type.FullName);
            if (origin == null || target == null) continue;
            var groups = code.Where(i => i.OpCode == OpCodes.Ldfld).Select(i => (FieldReference)i.Operand)
                .FirstOrDefault(f => f.DeclaringType.FullName == type.FullName &&
                    ListElement(f.FieldType)?.FullName == target.DeclaringType.FullName);
            if (groups == null || !SelectsMinimumIndex(select, groups)) continue;

            foreach (var apply in type.Methods.Where(m => m.HasBody && !m.IsStatic && m.Parameters.Count == 1 &&
                         m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32))
            {
                var body = apply.Body.Instructions;
                var active = body.FirstOrDefault(i => Calls(i, "UnityEngine.GameObject", "SetActive"));
                if (active == null || Local(active.Previous, false) is not int flag ||
                    Local(active.Previous.Previous, false) is not int root) continue;
                // Roots in each group receive (groupIndex == selectedIndex).
                var equal = body.FirstOrDefault(i => i.OpCode == OpCodes.Ceq && i.Previous?.OpCode == OpCodes.Ldarg_1 &&
                    Local(i.Next, true) == flag && Local(i.Previous.Previous, false).HasValue);
                if (equal == null) continue;
                int? groupIndex = Local(equal.Previous.Previous, false);
                var roots = body.Where(i => LoadsListItem(i, groups, groupIndex) &&
                        i.Operand is FieldReference f && f.DeclaringType.FullName == target.DeclaringType.FullName &&
                        ListElement(f.FieldType)?.FullName == "UnityEngine.GameObject" &&
                        i.Next?.Next?.Operand is MethodReference { Name: "get_Item" } && Local(i.Next.Next.Next, true) == root)
                    .Select(i => (FieldReference)i.Operand).FirstOrDefault();
                if (roots != null && PassesSelectedIndex(type, select, apply))
                    return new(origin.Name, groups.Name, target.Name, roots.Name);
            }
        }
        return null;
    }

    // list[index].field
    private static bool LoadsListItem(Instruction loadField, FieldReference list, int? index) =>
        loadField.OpCode == OpCodes.Ldfld && loadField.Previous?.Operand is MethodReference { Name: "get_Item" } &&
        Local(loadField.Previous.Previous, false) == index &&
        loadField.Previous.Previous?.Previous?.Operand is FieldReference member && member.FullName == list.FullName;

    private static bool SelectsMinimumIndex(MethodDefinition method, FieldReference groups)
    {
        // if (distance < minimum) { minimum = distance; selected = index; } ... return selected;
        var code = method.Body.Instructions;
        int? selected = Local(code[^1].Previous, false);
        if (selected == null || code[^1].OpCode != OpCodes.Ret ||
            !code.Any(i => Calls(i, "UnityEngine.Vector3", "op_Subtraction"))) return false;
        return code.Any(branch => branch.OpCode.Code is Code.Bge_Un or Code.Bge_Un_S &&
            Local(branch.Previous, false) is int minimum && Local(branch.Previous.Previous, false) is int distance &&
            Local(branch.Next, false) == distance && Local(branch.Next.Next, true) == minimum &&
            Local(branch.Next.Next.Next, false) is int index && Local(branch.Next.Next.Next.Next, true) == selected &&
            code.Any(i => LoadsListItem(i, groups, index) && Calls(i.Next, "UnityEngine.Transform", "get_position")) &&
            code.Any(i => Calls(i, "UnityEngine.Vector3", "get_sqrMagnitude") && Local(i.Next, true) == distance));
    }

    private static bool PassesSelectedIndex(TypeDefinition type, MethodDefinition select, MethodDefinition apply)
    {
        foreach (var method in type.Methods.Where(m => m.HasBody))
        {
            var body = method.Body.Instructions;
            foreach (var call in body.Where(i => i.Operand is MethodReference m && m.FullName == select.FullName))
            {
                if (Local(call.Next, true) is not int selected) continue;
                for (var i = call.Next.Next; i != null; i = i.Next)
                {
                    if (Local(i, true) == selected) break;
                    if (i.Operand is MethodReference m && m.FullName == apply.FullName && Local(i.Previous, false) == selected)
                        return true;
                }
            }
        }
        return false;
    }

    private static bool Calls(Instruction? instruction, string type, string name) =>
        instruction?.Operand is MethodReference method && method.DeclaringType.FullName == type && method.Name == name;

    private static TypeReference? ListElement(TypeReference type) =>
        type is GenericInstanceType list && list.ElementType.FullName == "System.Collections.Generic.List`1"
            ? list.GenericArguments[0] : null;

    private static int? Local(Instruction? instruction, bool store) => (instruction?.OpCode.Code, store) switch
    {
        (Code.Ldloc_0, false) or (Code.Stloc_0, true) => 0,
        (Code.Ldloc_1, false) or (Code.Stloc_1, true) => 1,
        (Code.Ldloc_2, false) or (Code.Stloc_2, true) => 2,
        (Code.Ldloc_3, false) or (Code.Stloc_3, true) => 3,
        (Code.Ldloc or Code.Ldloc_S, false) or (Code.Stloc or Code.Stloc_S, true) =>
            ((VariableDefinition)instruction.Operand).Index,
        _ => null
    };
}
