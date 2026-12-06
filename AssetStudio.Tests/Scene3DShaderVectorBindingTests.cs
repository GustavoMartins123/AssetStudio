using AssetStudio.Avalonia.Services;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace AssetStudio.Tests;

public sealed class Scene3DShaderVectorBindingTests
{
    [Fact]
    public void StartupReadsRenamedFieldsAndExcludesConditionalAndOverwrittenInputs()
    {
        using var module = ModuleDefinition.CreateModule("Scene", ModuleKind.Dll);
        var script = new TypeDefinition("", "Weather", TypeAttributes.Class, module.TypeSystem.Object);
        module.Types.Add(script);
        var x = new FieldDefinition("density", FieldAttributes.Public, module.TypeSystem.Single);
        var y = new FieldDefinition("falloff", FieldAttributes.Public, module.TypeSystem.Single);
        var replacement = new FieldDefinition("computed", FieldAttributes.Public, module.TypeSystem.Single);
        script.Fields.Add(x);
        script.Fields.Add(y);
        script.Fields.Add(replacement);

        var vector = new TypeReference("UnityEngine", "Vector4", module, module, true);
        var ctor = new MethodReference(".ctor", module.TypeSystem.Void, vector) { HasThis = true };
        ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var shader = new TypeReference("UnityEngine", "Shader", module, module);
        var setter = new MethodReference("SetGlobalVector", module.TypeSystem.Void, shader);
        setter.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        setter.Parameters.Add(new ParameterDefinition(vector));
        var start = new MethodDefinition("Start", MethodAttributes.Private, module.TypeSystem.Void);
        script.Methods.Add(start);
        var il = start.Body.GetILProcessor();

        EmitBinding("_Weather", x);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_R4, 2f);
        il.Emit(OpCodes.Stfld, replacement);
        EmitBinding("_Computed", replacement);
        var end = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, x);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un_S, end);
        EmitBinding("_Conditional", x);
        il.Append(end);

        var binding = Assert.Single(Scene3DShaderVectorBinding.Read(script));
        Assert.Equal("_Weather", binding.Property);
        Assert.Equal(new[] { x.Name, y.Name }, binding.Fields);

        void EmitBinding(string name, FieldDefinition first)
        {
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, first);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, y);
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Call, setter);
        }
    }
}
