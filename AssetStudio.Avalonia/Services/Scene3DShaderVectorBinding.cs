using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace AssetStudio.Avalonia.Services;

// Recover authored inputs to Shader.SetGlobalVector from player startup metadata.
internal sealed record Scene3DShaderVectorBinding(string Property, string[] Fields)
{
    internal static Scene3DShaderVectorBinding[] Read(TypeDefinition type)
    {
        if (!type.Fields.Any(IsSerializedFloat) || !type.Methods.Any(m => m.HasBody &&
            m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "SetGlobalVector", DeclaringType.FullName: "UnityEngine.Shader" })))
            return [];

        var candidates = new List<(MethodDefinition Method, Instruction Call, Scene3DShaderVectorBinding Binding)>();
        var visited = new HashSet<MethodDefinition>();
        var pending = new Stack<MethodDefinition>(type.Methods.Where(m => m.Name is "Awake" or "OnEnable" or "Start"));
        while (pending.TryPop(out var method))
        {
            if (!visited.Add(method) || !method.HasBody || method.IsStatic || method.HasParameters ||
                method.ReturnType.MetadataType != MetadataType.Void || method.Body.HasExceptionHandlers)
                continue;

            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.OpCode != OpCodes.Call || instruction.Operand is not MethodReference call)
                    continue;
                if (call.DeclaringType.FullName == "UnityEngine.Shader" && call.Name == "SetGlobalVector" &&
                    ReadBinding(type, instruction.Previous) is { } binding && AlwaysCalled(method, instruction))
                    candidates.Add((method, instruction, binding));
                else if (call is MethodDefinition local && local.DeclaringType == type && !local.IsStatic &&
                         !local.HasParameters && local.ReturnType.MetadataType == MetadataType.Void &&
                         instruction.Previous?.OpCode == OpCodes.Ldarg_0 && !visited.Contains(local) && AlwaysCalled(method, instruction))
                    pending.Push(local);
            }
        }
        if (candidates.Count == 0) return [];
        var writes = type.Methods.Where(m => m.HasBody && !m.IsConstructor)
            .SelectMany(m => m.Body.Instructions.Where(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldDefinition field && field.DeclaringType == type).Select(i => (Method: m, Store: i)))
            .ToLookup(w => ((FieldDefinition)w.Store.Operand).Name, StringComparer.Ordinal);
        return candidates.Where(c => c.Binding.Fields.All(f => HasAuthoredInput(f, c.Method, c.Call, writes)))
            .Select(c => c.Binding).ToArray();
    }

    // Plain fields retain the serialized value. Some controllers explicitly save that value
    // in Awake and restore it before applying optional gameplay modifiers. Read that authored
    // baseline only when it is present in the player's own code.
    private static bool HasAuthoredInput(string field, MethodDefinition method, Instruction call,
        ILookup<string, (MethodDefinition Method, Instruction Store)> writes)
    {
        var assignments = writes[field].ToArray();
        if (assignments.Length == 0) return true;
        if (assignments.Any(w => w.Method != method)) return false;
        foreach (var (_, restore) in assignments)
        {
            var saved = CopiedField(restore);
            if (saved == null || saved.DeclaringType != method.DeclaringType || IsSerializedFloat(saved) ||
                method.Body.Instructions.IndexOf(restore) >= method.Body.Instructions.IndexOf(call) || !AlwaysCalled(method, restore))
                continue;
            var saves = writes[saved.Name].ToArray();
            if (saves.Length != 1 || saves[0].Method.Name != "Awake" || saves[0].Method.HasParameters ||
                CopiedField(saves[0].Store) != restore.Operand || !AlwaysCalled(saves[0].Method, saves[0].Store))
                continue;
            var modifiers = assignments.Where(w => w.Store != restore).Select(w => w.Store).ToHashSet();
            return modifiers.Count == 0 || !CoversEveryReturn(method, modifiers.Contains);
        }
        return false;
    }

    private static FieldDefinition? CopiedField(Instruction store) =>
        store.Previous?.OpCode == OpCodes.Ldfld && store.Previous.Previous?.OpCode == OpCodes.Ldarg_0 &&
        store.Previous.Previous.Previous?.OpCode == OpCodes.Ldarg_0 ? store.Previous.Operand as FieldDefinition : null;

    private static bool IsSerializedFloat(FieldDefinition field) =>
        !field.IsStatic && !field.IsInitOnly && !field.IsNotSerialized && field.FieldType.MetadataType == MetadataType.Single &&
        (field.IsPublic || field.CustomAttributes.Any(a => a.AttributeType.FullName == "UnityEngine.SerializeField"));

    private static Scene3DShaderVectorBinding? ReadBinding(TypeDefinition type, Instruction? constructor)
    {
        if (constructor?.OpCode != OpCodes.Newobj || constructor.Operand is not MethodReference ctor ||
            ctor.DeclaringType.FullName != "UnityEngine.Vector4" || ctor.Parameters.Count is < 2 or > 4 ||
            !ctor.Parameters.All(p => p.ParameterType.MetadataType == MetadataType.Single))
            return null;

        var fields = new string[ctor.Parameters.Count];
        var input = constructor.Previous;
        for (int i = fields.Length - 1; i >= 0; --i)
        {
            if (input?.OpCode != OpCodes.Ldfld || input.Operand is not FieldDefinition field ||
                field.DeclaringType != type || !IsSerializedFloat(field) || input.Previous?.OpCode != OpCodes.Ldarg_0)
                return null;
            fields[i] = field.Name;
            input = input.Previous.Previous;
        }
        string? property = input?.OpCode.Code switch
        {
            Code.Ldstr => (string)input.Operand,
            Code.Ldsfld when input.Operand is FieldDefinition id && id.IsStatic && id.IsInitOnly => PropertyName(id),
            _ => null
        };
        return string.IsNullOrEmpty(property) ? null : new(property, fields);
    }

    private static string? PropertyName(FieldDefinition id)
    {
        var init = id.DeclaringType.Methods.FirstOrDefault(m => m.IsConstructor && m.IsStatic && m.HasBody);
        if (init == null) return null;
        var stores = init.Body.Instructions.Where(i => i.OpCode == OpCodes.Stsfld && i.Operand == id).ToArray();
        if (stores.Length != 1) return null;
        var call = stores[0].Previous;
        return call?.OpCode == OpCodes.Call && call.Operand is MethodReference { FullName: "System.Int32 UnityEngine.Shader::PropertyToID(System.String)" } &&
               call.Previous?.OpCode == OpCodes.Ldstr ? (string)call.Previous.Operand : null;
    }

    // A setter behind a gameplay condition cannot establish an initial scene value.
    // Follow both sides of unknown branches and the player side of Application.isPlaying.
    private static bool AlwaysCalled(MethodDefinition method, Instruction call) => CoversEveryReturn(method, i => i == call);

    private static bool CoversEveryReturn(MethodDefinition method, Func<Instruction, bool> matches)
    {
        var pending = new Stack<Instruction>();
        var seen = new HashSet<Instruction>();
        bool reached = false;
        pending.Push(method.Body.Instructions[0]);
        while (pending.TryPop(out var i))
        {
            if (!seen.Add(i)) continue;
            if (matches(i)) { reached = true; continue; }
            if (i.OpCode == OpCodes.Ret) return false;
            if (i.OpCode.FlowControl == FlowControl.Throw) continue;
            if (i.OpCode.FlowControl == FlowControl.Branch)
            {
                if (i.Operand is not Instruction target) return false;
                pending.Push(target);
                continue;
            }
            if (i.OpCode.FlowControl == FlowControl.Cond_Branch)
            {
                if (i.Previous?.Operand is MethodReference { FullName: "System.Boolean UnityEngine.Application::get_isPlaying()" } &&
                    i.OpCode.Code is Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S)
                {
                    pending.Push(i.OpCode.Code is Code.Brtrue or Code.Brtrue_S ? (Instruction)i.Operand : i.Next);
                    continue;
                }
                if (i.Operand is Instruction branch) pending.Push(branch);
                else if (i.Operand is Instruction[] cases)
                    foreach (var target in cases) pending.Push(target);
            }
            if (i.Next != null) pending.Push(i.Next);
        }
        return reached;
    }
}
