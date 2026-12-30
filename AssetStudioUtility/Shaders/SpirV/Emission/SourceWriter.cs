using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    private readonly ShaderQuery query;
    private readonly ShaderTarget target;
    private readonly CancellationToken cancellation;
    private readonly ImmutableArray<ShaderBinding> bindings;
    private readonly Dictionary<uint, string> names = [];
    private readonly Dictionary<(uint, uint), string> members = [];
    private readonly Dictionary<uint, (string Image, string Sampler)> pairs = [];
    private readonly Dictionary<uint, string> aliases = [];
    private readonly List<string> entryParameters = [];
    private readonly List<string> helperParameters = [];
    private readonly List<string> helperArguments = [];
    private readonly List<string> localDeclarations = [];
    private readonly StringBuilder code = new();
    private readonly StringBuilder prefix = new();
    private readonly StringBuilder types = new();
    private readonly HashSet<string> extensions = [];
    private bool hasOutputs;
    private bool inEntry;
    private int indentation;
    private bool IsMetal => target == ShaderTarget.Msl;
    private bool IsHlsl => target == ShaderTarget.Hlsl;
    private bool IsEs => target == ShaderTarget.GlslEs;
    private readonly GlslEsProfile esProfile;
    private bool IsEs300 => IsEs && esProfile == GlslEsProfile.Es300;
    private bool IsGl => target is ShaderTarget.Glsl or ShaderTarget.GlslEs;
    private SpirvStage Stage => query.Entry.Stage;
    private ShaderInterface Signature => query.Interface;
    private string EntryName => IsMetal ? "shaderMain" : "main";
    private WordInstruction Def(uint id) => query.Program.Definition(id);

    private SourceWriter(ShaderQuery selection, ShaderTarget profile, CancellationToken token, GlslEsProfile esProfile)
    {
        query = selection;
        target = profile;
        this.esProfile = esProfile;
        cancellation = token;
        bindings = query.Bindings(target);
    }

    internal static GeneratedShader Write(ShaderQuery query, ShaderTarget target, CancellationToken cancellation,
        GlslEsProfile esProfile)
    {
        cancellation.ThrowIfCancellationRequested();
        ShaderTiming.Mark("emission.begin");
        try { return new SourceWriter(query, target, cancellation, esProfile).Generate(); }
        finally { ShaderTiming.Mark("emission.end"); }
    }

    private GeneratedShader Generate()
    {
        if (query.Program.IsPartial)
            throw new ShaderFault(ShaderStatus.Unsupported, "Incomplete SPIR-V cannot be executed.");
        if (!IsDesktopPrimitiveStage && Stage is not (SpirvStage.Vertex or SpirvStage.Fragment or SpirvStage.Compute))
            throw Unsupported(Def(query.Entry.Function), $"Execution model {Stage}");
        var profile = Profile();
        WriteInterface();
        FindSamplers();
        WriteResources();
        foreach (var function in query.Functions)
        {
            cancellation.ThrowIfCancellationRequested();
            Function(function);
        }
        return new GeneratedShader(prefix.Append(types).Append(code).ToString(), EntryName,
            profile, bindings, names.ToImmutableDictionary());
    }

    private string Profile()
    {
        switch (target)
        {
            case ShaderTarget.Glsl:
                prefix.AppendLine("#version 450 core");
                if (Stage == SpirvStage.Vertex && Signature.Outputs.Any(static v => v.BuiltIn is 9 or 10 && v.Usage != ShaderUsage.Declared))
                    prefix.AppendLine("#extension GL_ARB_shader_viewport_layer_array : require");
                return "GLSL 4.50";
            case ShaderTarget.GlslEs:
                if (esProfile is not (GlslEsProfile.Es300 or GlslEsProfile.Es310))
                    throw Unsupported(Def(query.Entry.Function), $"GLSL ES profile {(int)esProfile}");
                if (IsEs300 && Stage == SpirvStage.Compute)
                    throw Unsupported(Def(query.Entry.Function), "Compute in GLSL ES 3.00 (requires 3.10)");
                prefix.AppendLine(IsEs300 ? "#version 300 es" : "#version 310 es").AppendLine("precision highp float;")
                    .AppendLine("precision highp int;").AppendLine("precision highp sampler2D;");
                return IsEs300 ? "GLSL ES 3.00" : "GLSL ES 3.10";
            case ShaderTarget.Hlsl:
                return Stage switch
                {
                    SpirvStage.Vertex => "vs_5_0",
                    SpirvStage.Fragment => "ps_5_0",
                    _ => "cs_5_0"
                };
            case ShaderTarget.Msl:
                prefix.AppendLine("#include <metal_stdlib>").AppendLine("using namespace metal;");
                return "MSL 2.3 macOS";
            default:
                throw new ShaderFault(ShaderStatus.Unsupported, $"Unknown target {target}.");
        }
    }

    private ShaderFault Unsupported(WordInstruction at, string detail)
        => new(ShaderStatus.Unsupported, $"{detail} cannot be represented in {target} (Op{at.Op}).", at);

    private static ShaderFault Invalid(WordInstruction at, string detail)
        => new(ShaderStatus.Invalid, detail, at);

    private void Line(string text)
        => code.Append(' ', indentation * 4).AppendLine(text);

    private void Open(string header)
    {
        Line(header + " {");
        ++indentation;
    }

    private void Close(string suffix = "")
    {
        --indentation;
        Line("}" + suffix);
    }

    private void Parameter(string type, string name, string attribute)
    {
        entryParameters.Add($"{type} {name} {attribute}");
        HelperParameter(type, name);
    }

    private void HelperParameter(string type, string name)
    {
        helperParameters.Add($"{type} {name}");
        helperArguments.Add(name);
    }

    private void RequireExtension(string extension)
    {
        if (extensions.Add(extension))
            prefix.AppendLine($"#extension {extension} : require");
    }

    private string GlWidth(string extension, string type)
    {
        RequireExtension(extension);
        return type;
    }

    private string VectorType(string scalar, uint count)
    {
        if (count is < 2 or > 4)
            throw new ShaderFault(ShaderStatus.Unsupported, $"Unsupported vector width {count}.");
        if (!IsGl)
            return scalar + count;
        return scalar switch
        {
            "float" => $"vec{count}",
            "uint" => $"uvec{count}",
            "int" => $"ivec{count}",
            "bool" => $"bvec{count}",
            "double" => $"dvec{count}",
            "float16_t" => $"f16vec{count}",
            "int16_t" => $"i16vec{count}",
            "uint16_t" => $"u16vec{count}",
            "int64_t" => $"i64vec{count}",
            "uint64_t" => $"u64vec{count}",
            _ => throw new ShaderFault(ShaderStatus.Unsupported, $"Unsupported vector component {scalar}.")
        };
    }

    private string Type(uint id)
    {
        var type = Def(id);
        return type.Op switch
        {
            19 => "void",
            20 => "bool",
            21 when type[1] == 32 => type[2] == 1 ? "int" : "uint",
            22 when type[1] == 32 => "float",
            22 when type[1] == 64 && target == ShaderTarget.Glsl => "double",
            22 when type[1] == 16 && target == ShaderTarget.Glsl =>
                GlWidth("GL_EXT_shader_explicit_arithmetic_types_float16", "float16_t"),
            21 when type[1] == 16 && target == ShaderTarget.Glsl =>
                GlWidth("GL_EXT_shader_explicit_arithmetic_types_int16", type[2] == 1 ? "int16_t" : "uint16_t"),
            21 when type[1] == 64 && target == ShaderTarget.Glsl =>
                GlWidth("GL_ARB_gpu_shader_int64", type[2] == 1 ? "int64_t" : "uint64_t"),
            23 when Def(type[1]).Op is 20 or 21 or 22 => VectorType(Type(type[1]), type[2]),
            24 when Def(type[1]).Op == 23 => MatrixType(type),
            30 => Structure(type),
            _ => throw Unsupported(type, $"Type %{id}")
        };
    }

    private string MatrixType(WordInstruction type)
    {
        uint rows = Def(type[1])[2], columns = type[2];
        if (Type(Def(type[1])[1]) != "float" || rows is < 2 or > 4 || columns is < 2 or > 4)
            throw Unsupported(type, "Matrix dimensions or precision");
        // HLSL indexes rows first. Keeping SPIR-V columns as HLSL rows makes dynamic indexing exact.
        return $"{(IsGl ? "mat" : "float")}{columns}x{rows}";
    }

    private string Declaration(uint typeId, string name)
    {
        var type = Def(typeId);
        while (type.Op == 28)
        {
            var length = query.Constant(type[2]);
            if (length == 0)
                throw Invalid(type, "An array cannot have zero elements.");
            name += $"[{length}]";
            type = Def(type[1]);
        }
        return $"{Type(type[0])} {name}";
    }

    private string ScalarLiteral(WordInstruction constant)
    {
        var value = query.Constant(constant[1]);
        var bits = unchecked((uint)value);
        return Type(constant[0]) switch
        {
            "bool" => bits != 0 ? "true" : "false",
            "uint" => bits.ToString(CultureInfo.InvariantCulture) + "u",
            "int" => bits == 0x80000000 ? "(-2147483647 - 1)" : unchecked((int)bits).ToString(CultureInfo.InvariantCulture),
            "float" => FloatLiteral(bits),
            "float16_t" => GlWidth("GL_EXT_shader_explicit_arithmetic_types_int16",
                $"uint16BitsToFloat16(uint16_t(0x{bits:X4}u))"),
            "double" => $"packDouble2x32(uvec2(0x{bits:X8}u, 0x{value >> 32:X8}u))",
            "int16_t" => $"int16_t(0x{bits:X4}u)",
            "uint16_t" => $"uint16_t(0x{bits:X4}u)",
            "int64_t" => $"int64_t(0x{value:X16}ul)",
            "uint64_t" => $"0x{value:X16}ul",
            _ => throw Unsupported(constant, "Non-scalar literal")
        };
    }

    private string FloatLiteral(uint bits)
    {
        var value = BitConverter.UInt32BitsToSingle(bits);
        if (!float.IsFinite(value) || float.IsSubnormal(value) || bits == 0x80000000)
            return BitCast("uint", "float", 1, $"0x{bits:X8}u");
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.IndexOfAny(['.', 'E']) < 0 ? text + ".0" : text;
    }

    private string Value(uint id)
    {
        if (aliases.TryGetValue(id, out var alias))
            return alias;
        if (names.TryGetValue(id, out var name))
            return name;
        var d = Def(id);
        if (d.Op is 41 or 42 or 43 or 48 or 49 or 50 or 52)
            return aliases[id] = ScalarLiteral(d);
        if (d.Op is 44 or 51)
            return aliases[id] = CompositeConstant(d);
        if (d.Op == 46)
        {
            var t = Def(d[0]);
            var scalar = t.Op == 23 ? Def(t[1]) : t;
            if (scalar.Op is not (20 or 21 or 22))
                throw Unsupported(d, "Composite null");
            return aliases[id] = $"{Type(d[0])}({(scalar.Op == 20 ? "false" : "0")})";
        }
        throw Unsupported(d, $"Value %{id}");
    }

    private string CompositeConstant(WordInstruction d)
    {
        var type = Def(d[0]);
        if (type.Op == 28 && Def(type[1]).Op is 20 or 21 or 22 or 23 or 24)
        {
            ulong length = query.Constant(type[2]);
            if (length == 0 || length != (ulong)(d.Count - 2))
                throw Invalid(d, "Constant array length differs from its initializer.");
            for (int i = 2; i < d.Count; ++i)
                if (Def(d[i])[0] != type[1])
                    throw Invalid(d, "Constant array element type mismatch.");
            string name = $"elements{d[1]}";
            string element = Type(type[1]);
            string qualifier = IsGl ? "const" : IsHlsl ? "static const" : "constant";
            string values = Arguments(d, 2);
            string initializer = IsGl ? $"{element}[{length}]({values})" : $"{{ {values} }}";
            types.AppendLine($"{qualifier} {element} {name}[{length}] = {initializer};");
            return name;
        }
        if (type.Op is not (23 or 24) || (type.Op == 24 && Def(type[1]).Op != 23))
            throw Unsupported(d, "Constant aggregate");
        for (int i = 2; i < d.Count; ++i)
            if (Def(d[i])[0] != type[1])
                throw Invalid(d, "Composite component type mismatch.");
        return Construct(d[0], Arguments(d, 2));
    }

    private string Arguments(WordInstruction d, int start)
    {
        var values = new string[d.Count - start];
        for (int i = start; i < d.Count; ++i)
            values[i - start] = Value(d[i]);
        return string.Join(", ", values);
    }

    private string Construct(uint type, string args) => $"{Type(type)}({args})";
}
