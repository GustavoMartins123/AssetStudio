using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    // SPIR-V 1.6, Execution Mode, BuiltIn, Decoration. GLSL 4.50 / ESSL 3.10 §4.3, §4.4, §7.
    private void WriteInterface()
    {
        if (Stage == SpirvStage.Compute)
        {
            if (Signature.WorkgroupSize.Length != 3 || Signature.WorkgroupSize.Any(static n => n == 0))
                throw Invalid(Def(query.Entry.Function), "Missing workgroup size.");
            var size = Signature.WorkgroupSize;
            if (IsHlsl && (size[0] > 1024 || size[1] > 1024 || size[2] > 64 ||
                (ulong)size[0] * size[1] * size[2] > 1024))
                throw Unsupported(Def(query.Entry.Function), "Shader Model 5 thread group size");
            if (IsGl)
                Line($"layout(local_size_x = {size[0]}, local_size_y = {size[1]}, local_size_z = {size[2]}) in;");
        }
        if (IsDesktopPrimitiveStage)
            PrimitiveLayout();
        else foreach (var mode in Signature.Modes)
        {
            switch (mode[1])
            {
                case 7 or 8 when Stage == SpirvStage.Fragment:
                case 12 when Stage == SpirvStage.Fragment:
                case 17 or 38 when Stage == SpirvStage.Compute:
                    break;
                case 9 when Stage == SpirvStage.Fragment && IsGl && !IsEs300:
                    Line("layout(early_fragment_tests) in;");
                    break;
                case 9 when Stage == SpirvStage.Fragment && IsHlsl:
                    break;
                default:
                    throw Unsupported(mode, $"Execution mode {mode[1]}");
            }
        }
        InterfaceBlock(true);
        InterfaceBlock(false);
    }

    private void InterfaceBlock(bool input)
    {
        var variables = input ? Signature.Inputs : Signature.Outputs;
        bool opened = false;
        bool link = IsHlsl && (input ? Stage == SpirvStage.Fragment : Stage == SpirvStage.Vertex);
        bool preserveSlots = link && input && variables.Any(v => v.Usage != ShaderUsage.Declared && !v.BuiltIn.HasValue);
        if (preserveSlots && !variables.Any(v => v.BuiltIn == 15))
        {
            // SM5 links registers, including the position written before the first varying.
            // The rasterizer supplies SV_Position even when the fragment does not read it.
            Open("struct ShaderInputs");
            Line("float4 rasterPosition : SV_Position;");
            opened = true;
        }
        IEnumerable<ShaderVariable> ordered = variables;
        if (link)
            ordered = variables.OrderBy(v => v.BuiltIn == (input ? 15u : 0u) ? 0 : v.BuiltIn.HasValue ? 2 : 1)
                .ThenBy(v => v.Location);
        foreach (var variable in ordered)
        {
            cancellation.ThrowIfCancellationRequested();
            if (variable.Usage == ShaderUsage.Declared && !(preserveSlots && variable.BuiltIn is null or 15))
                continue;
            var id = variable.Id;
            bool invariant = query.Program.Decoration(id, 18) != null ||
                variable.Member is { } member && query.Program.Decoration(Def(Def(id)[0])[2], 18, member) != null;
            if (invariant && (!IsGl || input))
                throw Unsupported(Def(id), "Invariant interface in this profile");
            if (!IsGl && input && variable.BuiltIn == 15 && variable.Usage != ShaderUsage.Declared &&
                Signature.Modes.Any(static m => m[1] == 8))
                throw Unsupported(Def(id), "Lower-left fragment coordinates without the viewport height");
            if (IsDesktopPrimitiveStage && Def(variable.TypeId).Op == 28)
            {
                PerVertexInterface(variable, input);
                continue;
            }
            var type = Type(variable.TypeId);
            string name = variable.Member.HasValue ? $"a{id}_{variable.Member}" : $"a{id}";
            if (variable.Index.GetValueOrDefault() != 0 || (variable.Component.GetValueOrDefault() != 0 && (IsEs || !IsGl)))
                throw Unsupported(Def(id), "Component packing or dual-source blending");
            if (IsGl)
            {
                name = GlInterface(variable, input, type, name);
                if (invariant)
                    Line($"invariant {name};");
            }
            else if (IsMetal && input && variable.BuiltIn.HasValue)
            {
                Parameter(type, name, MetalAttribute(variable, input));
            }
            else
            {
                if (!opened)
                {
                    opened = true;
                    Open(input ? "struct ShaderInputs" : "struct ShaderOutputs");
                }
                string attribute = IsHlsl ? HlslSemantic(variable, input) : MetalAttribute(variable, input);
                // D3D11 requires unsigned scalar signatures for these system values.
                // Restore the original integer interpretation at each load.
                bool unsignedSystemValue = IsHlsl && type == "int" && variable.BuiltIn is 5 or 6 or 7 or 9 or 10 or 18 or 42 or 43;
                Line($"{Interpolation(variable, input)}{(unsignedSystemValue ? "uint" : type)} {name} {attribute};");
                name = (input ? "shaderIn." : "shaderOut.") + name;
                if (unsignedSystemValue)
                    unsignedSemantics.Add(name);
            }
            if (variable.Member.HasValue)
                members.Add((id, variable.Member.Value), name);
            else
                names.Add(id, name);
        }
        if (!opened)
            return;
        Close(";");
        if (input)
            Parameter("ShaderInputs", "shaderIn", IsMetal ? "[[stage_in]]" : "");
        else
        {
            hasOutputs = true;
        }
    }

    private string Interpolation(ShaderVariable v, bool input)
    {
        if (v.BuiltIn.HasValue || !IsDesktopPrimitiveStage && (input ? Stage != SpirvStage.Fragment : Stage != SpirvStage.Vertex))
            return "";
        if (IsMetal)
            return "";
        return v.Interpolation.ToLowerInvariant() switch
        {
            "" or "smooth" or "linear" => "",
            "flat" => IsHlsl ? "nointerpolation " : "flat ",
            "noperspective" when !IsEs => "noperspective ",
            "centroid noperspective" or "sample noperspective" when !IsEs => v.Interpolation + " ",
            "centroid" => "centroid ",
            "sample" when !IsEs => "sample ",
            _ => throw Unsupported(Def(v.Id), $"Interpolation {v.Interpolation}")
        };
    }

    private string GlInterface(ShaderVariable v, bool input, string type, string name)
    {
        if (v.BuiltIn is uint builtin)
        {
            var value = builtin switch
            {
                0 => "gl_Position",
                1 => "gl_PointSize",
                5 or 42 => "gl_VertexID",
                6 or 43 => "gl_InstanceID",
                7 when input && Stage == SpirvStage.Geometry => "gl_PrimitiveIDIn",
                7 when !IsEs => "gl_PrimitiveID",
                8 when Stage is SpirvStage.Geometry or SpirvStage.Hull => "gl_InvocationID",
                9 when !IsEs && LayerInterface(input) => "gl_Layer",
                10 when !IsEs && LayerInterface(input) => "gl_ViewportIndex",
                13 when Stage == SpirvStage.Domain => "gl_TessCoord",
                14 when Stage is SpirvStage.Hull or SpirvStage.Domain => "gl_PatchVerticesIn",
                15 => "gl_FragCoord",
                16 => "gl_PointCoord",
                17 => "gl_FrontFacing",
                18 when !IsEs => "gl_SampleID",
                19 when !IsEs => "gl_SamplePosition",
                22 => "gl_FragDepth",
                23 when !IsEs => "gl_HelperInvocation",
                24 => "gl_NumWorkGroups",
                25 => "gl_WorkGroupSize",
                26 => "gl_WorkGroupID",
                27 => "gl_LocalInvocationID",
                28 => "gl_GlobalInvocationID",
                29 => "gl_LocalInvocationIndex",
                _ => throw Unsupported(Def(v.Id), $"GL builtin {builtin}")
            };
            if (builtin == 15 && Signature.Modes.Any(static m => m[1] == 7))
            {
                if (IsEs)
                    throw Unsupported(Def(v.Id), "Upper-left fragment coordinate input");
                Line("layout(origin_upper_left) in vec4 gl_FragCoord;");
            }
            return input && type != "bool" ? $"{type}({value})" : value;
        }
        uint location = v.Location ?? throw Invalid(Def(v.Id), "Interface location is absent.");
        string component = v.Component is > 0 ? $", component = {v.Component}" : "";
        bool namedVarying = IsEs && (Stage == SpirvStage.Vertex && !input || Stage == SpirvStage.Fragment && input);
        name = namedVarying ? $"varying{location}" : $"{StagePrefix}{name}";
        string layout = namedVarying ? "" : $"layout(location = {location}{component}) ";
        Line($"{layout}{Interpolation(v, input)}{(input ? "in" : "out")} {type} {name};");
        return name;
    }

    // Direct3D 11 system-value semantics, Shader Model 5.
    private string HlslSemantic(ShaderVariable v, bool input)
    {
        if (v.BuiltIn is uint builtin)
            return ": " + (builtin switch
            {
                0 or 15 => "SV_Position",
                5 or 42 => "SV_VertexID",
                6 or 43 => "SV_InstanceID",
                7 => "SV_PrimitiveID",
                9 when LayerInterface(input) => "SV_RenderTargetArrayIndex",
                10 when LayerInterface(input) => "SV_ViewportArrayIndex",
                17 => "SV_IsFrontFace",
                18 => "SV_SampleIndex",
                22 => "SV_Depth",
                26 => "SV_GroupID",
                27 => "SV_GroupThreadID",
                28 => "SV_DispatchThreadID",
                29 => "SV_GroupIndex",
                _ => throw Unsupported(Def(v.Id), $"HLSL builtin {builtin}")
            });
        var location = v.Location ?? throw Invalid(Def(v.Id), "Missing semantic location.");
        if (input || Stage != SpirvStage.Fragment)
            return $": TEXCOORD{location}";
        if (location >= 8)
            throw Unsupported(Def(v.Id), "D3D11 render target index");
        return $": SV_Target{location}";
    }

    // Metal Shading Language 2.3, attributes for function inputs and outputs.
    private string MetalAttribute(ShaderVariable v, bool input)
    {
        if (v.BuiltIn is uint builtin)
        {
            var attribute = builtin switch
            {
                0 or 15 => "position",
                1 => "point_size",
                5 or 42 => "vertex_id",
                6 or 43 => "instance_id",
                7 => "primitive_id",
                16 => "point_coord",
                17 => "front_facing",
                18 => "sample_id",
                22 => "depth(any)",
                24 => "threadgroups_per_grid",
                25 => "threads_per_threadgroup",
                26 => "threadgroup_position_in_grid",
                27 => "thread_position_in_threadgroup",
                28 => "thread_position_in_grid",
                29 => "thread_index_in_threadgroup",
                _ => throw Unsupported(Def(v.Id), $"Metal builtin {builtin}")
            };
            return $"[[{attribute}]]";
        }
        var location = v.Location ?? throw Invalid(Def(v.Id), "Missing attribute location.");
        if (input && Stage == SpirvStage.Vertex)
            return $"[[attribute({location})]]";
        if (!input && Stage == SpirvStage.Fragment)
            return $"[[color({location})]]";
        var qualifier = v.Interpolation.ToLowerInvariant() switch
        {
            "" or "linear" or "smooth" => "",
            "flat" => ", flat",
            "noperspective" => ", center_no_perspective",
            "centroid" => ", centroid_perspective",
            "sample" => ", sample_perspective",
            _ => throw Unsupported(Def(v.Id), $"Interpolation {v.Interpolation}")
        };
        return $"[[user(locn{location}){qualifier}]]";
    }
}
