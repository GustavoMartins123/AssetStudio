using System.Collections.Generic;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    private readonly Dictionary<(uint, uint), string> perVertexFields = [];
    private bool IsDesktopPrimitiveStage => target == ShaderTarget.Glsl &&
        Stage is SpirvStage.Geometry or SpirvStage.Hull or SpirvStage.Domain;

    private bool LayerInterface(bool input) => input
        ? Stage == SpirvStage.Fragment
        : Stage is SpirvStage.Vertex or SpirvStage.Geometry;

    // SPIR-V 1.6 §3.6 Execution Mode. GLSL 4.50 §§4.4, 7.1, 8.16.
    private void PrimitiveLayout()
    {
        bool geometry = Stage == SpirvStage.Geometry;
        bool domain = Stage == SpirvStage.Domain;
        var seen = new HashSet<string>();
        foreach (var mode in Signature.Modes)
        {
            uint kind = mode[1];
            bool count = kind is 0 or 26;
            if (mode.Count != (count ? 3 : 2) || count && mode[2] == 0 || mode.Op != 16)
                throw Invalid(mode, "Invalid primitive execution mode operands.");
            (string group, string value) = kind switch
            {
                0 when geometry => ("invocations", $"invocations = {mode[2]}"),
                19 when geometry => ("input", "points"),
                20 when geometry => ("input", "lines"),
                21 when geometry => ("input", "lines_adjacency"),
                22 when geometry || domain => ("input", "triangles"),
                23 when geometry => ("input", "triangles_adjacency"),
                24 when domain => ("input", "quads"),
                25 when domain => ("input", "isolines"),
                26 when geometry => ("vertices", $"max_vertices = {mode[2]}"),
                26 when Stage == SpirvStage.Hull => ("vertices", $"vertices = {mode[2]}"),
                27 when geometry => ("output", "points"),
                28 when geometry => ("output", "line_strip"),
                29 when geometry => ("output", "triangle_strip"),
                1 when domain => ("spacing", "equal_spacing"),
                2 when domain => ("spacing", "fractional_even_spacing"),
                3 when domain => ("spacing", "fractional_odd_spacing"),
                4 when domain => ("order", "cw"),
                5 when domain => ("order", "ccw"),
                10 when domain => ("point", "point_mode"),
                _ => throw Unsupported(mode, $"Primitive execution mode {kind}")
            };
            if (!seen.Add(group))
                throw Invalid(mode, "Conflicting primitive execution modes.");
            Line($"layout({value}) {(group is "vertices" or "output" ? "out" : "in")};");
        }
        if (geometry && (!seen.Contains("input") || !seen.Contains("output")) ||
            !domain && !seen.Contains("vertices") || domain && !seen.Contains("input"))
            throw Unsupported(Def(query.Entry.Function), "Missing primitive layout");
    }

    private void PerVertexInterface(ShaderVariable variable, bool input)
    {
        var array = Def(variable.TypeId);
        var element = Def(array[1]);
        uint id = variable.Id;
        if (variable.BuiltIn is 11 or 12 && Stage is SpirvStage.Hull or SpirvStage.Domain)
        {
            names.Add(id, variable.BuiltIn == 11 ? "gl_TessLevelOuter" : "gl_TessLevelInner");
            return;
        }
        if (!input && Stage != SpirvStage.Hull || variable.Member.HasValue ||
            query.Program.Decoration(id, 15) != null || variable.Component.GetValueOrDefault() != 0)
            throw Unsupported(Def(id), "Primitive patch or packed array interface");
        if (element.Op == 30)
        {
            for (uint i = 0; i < element.Count - 1; ++i)
            {
                perVertexFields[(id, i)] = query.Program.Decoration(element[0], 11, i) switch
                {
                    0 => "gl_Position", 1 => "gl_PointSize", 3 => "gl_ClipDistance", 4 => "gl_CullDistance",
                    _ => throw Unsupported(element, "Unknown per-vertex block member")
                };
            }
            names.Add(id, input ? "gl_in" : "gl_out");
            return;
        }
        if (variable.Location is not { } location || variable.BuiltIn.HasValue)
            throw Unsupported(Def(id), "Primitive interface without a location");
        string name = $"{StagePrefix}a{id}";
        names.Add(id, name);
        Line($"layout(location = {location}) {Interpolation(variable, input)}{(input ? "in" : "out")} {Type(element[0])} {name}[];");
    }
}
