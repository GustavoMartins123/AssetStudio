using System;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    // SPIR-V 1.6 §3.42, conversion, arithmetic, logical, bit and derivative instructions.
    private string Expression(WordInstruction d)
    {
        if (IsEs300 && d.Op is >= 201 and <= 205)
            throw Unsupported(d, "Integer bit functions in GLSL ES 3.00");
        string a = Value(d[2]);
        if (d.Op is >= 109 and <= 115)
            return Construct(d[0], a);
        if (d.Op == 124)
        {
            var source = Components(Def(d[2])[0]);
            var result = Components(d[0]);
            if (source.Count != result.Count)
                throw Unsupported(d, "Bitcast between unequal vector widths");
            if (IsHlsl && source.Base == "float" && result.Base is "uint" or "int" &&
                IntegerView(d[2], a, result.Base, result.Count) is { } exact)
                return exact;
            return BitCast(source.Base, result.Base, result.Count, a);
        }
        return d.Op switch
        {
            126 or 127 => $"-({a})",
            154 => $"any({a})",
            155 => $"all({a})",
            156 => $"isnan({a})",
            157 => $"isinf({a})",
            168 => IsGl && Def(d[0]).Op == 23 ? $"not({a})" : "!" + a,
            169 => SelectValue(d, a),
            200 => "~" + a,
            201 => InsertBits(d, a),
            202 or 203 => ExtractBits(d, a),
            204 => $"{(IsGl ? "bitfieldReverse" : IsHlsl ? "reversebits" : "reverse_bits")}({a})",
            205 => $"{Type(d[0])}({(IsGl ? "bitCount" : IsHlsl ? "countbits" : "popcount")}({a}))",
            >= 207 and <= 215 => Derivative(d, a),
            >= 128 and <= 148 or >= 164 and <= 199 => Binary(d, a, Value(d[3])),
            _ => throw Unsupported(d, "Expression")
        };
    }

    private string InsertBits(WordInstruction d, string original)
    {
        string source = Value(d[3]), offset = Value(d[4]), count = Value(d[5]);
        if (IsGl)
            return $"bitfieldInsert({original}, {source}, int({offset}), int({count}))";
        if (IsMetal)
            return $"insert_bits({original}, {source}, uint({offset}), uint({count}))";
        var (scalar, width) = Components(d[0]);
        if (scalar is not ("int" or "uint"))
            throw Unsupported(d, "Bit-field component width");
        string unsigned = width == 1 ? "uint" : VectorType("uint", width);
        string shift = $"(uint({offset}) & 31u)";
        string mask = $"mask{d[1]}";
        Line($"uint {mask} = (uint({count}) == 32u ? 0xffffffffu : (1u << (uint({count}) & 31u)) - 1u) << {shift};");
        return Construct(d[0], $"({unsigned}({original}) & ~{mask}) | (({unsigned}({source}) << {shift}) & {mask})");
    }

    // SPIR-V 1.6 OpBitFieldSExtract and OpBitFieldUExtract choose extension by
    // opcode. The signedness of the result type can differ from that choice.
    private string ExtractBits(WordInstruction d, string operand)
    {
        var (scalar, width) = Components(d[0]);
        if (scalar is not ("int" or "uint"))
            throw Unsupported(d, "Bit-field component width");
        string extension = d.Op == 202 ? "int" : "uint";
        string As(string kind, string value) =>
            $"{(width == 1 ? kind : VectorType(kind, width))}({value})";
        string offset = Value(d[3]), count = Value(d[4]);
        string value;
        if (IsGl)
            value = $"bitfieldExtract({As(extension, operand)}, int({offset}), int({count}))";
        else if (IsMetal)
            value = $"extract_bits({As(extension, operand)}, uint({offset}), uint({count}))";
        else
        {
            // SM5 masks shift counts to five bits. An empty field needs an
            // explicit result, including the legal case offset=32, count=0.
            string left = $"{As("uint", operand)} << ((32u - uint({offset}) - uint({count})) & 31u)";
            string right = $"{As(extension, left)} >> ((32u - uint({count})) & 31u)";
            value = $"(uint({count}) == 0u ? {As(extension, "0")} : ({right}))";
        }
        return scalar == extension ? value : As(scalar, value);
    }

    private (string Base, uint Count) Components(uint id)
    {
        var type = Def(id);
        return type.Op == 23 ? (Type(type[1]), type[2]) : (Type(id), 1u);
    }

    private string BitCast(string from, string to, uint width, string operand)
    {
        string type = width == 1 ? to : VectorType(to, width);
        if (IsMetal) return $"as_type<{type}>({operand})";
        if (IsHlsl) return $"as{to}({operand})";
        if (from != to && (from is "double" or "float16_t" || to is "double" or "float16_t"))
        {
            string intrinsic = (from, to) switch
            {
                ("double", "uint64_t") => "doubleBitsToUint64",
                ("double", "int64_t") => "doubleBitsToInt64",
                ("uint64_t", "double") => "uint64BitsToDouble",
                ("int64_t", "double") => "int64BitsToDouble",
                ("float16_t", "uint16_t") => "float16BitsToUint16",
                ("float16_t", "int16_t") => "float16BitsToInt16",
                ("uint16_t", "float16_t") => "uint16BitsToFloat16",
                ("int16_t", "float16_t") => "int16BitsToFloat16",
                _ => throw new ShaderFault(ShaderStatus.Unsupported, $"Bitcast from {from} to {to}.")
            };
            return $"{intrinsic}({operand})";
        }
        if (from == to || from != "float" && to != "float")
            return $"{type}({operand})";
        string name = from == "float" ? to == "uint" ? "floatBitsToUint" : "floatBitsToInt"
            : from == "uint" ? "uintBitsToFloat" : "intBitsToFloat";
        return $"{name}({operand})";
    }

    private string Binary(WordInstruction d, string a, string b)
    {
        switch (d.Op)
        {
            case 139:
                throw Unsupported(d, "Signed modulo with divisor sign");
            case 140:
                return IsGl ? $"({a} - {b} * trunc({a} / {b}))" : $"fmod({a}, {b})";
            case 141:
                return IsGl ? $"mod({a}, {b})" : $"({a} - {b} * floor({a} / {b}))";
            case 144 or 145 or 146:
                return IsHlsl ? $"mul({b}, {a})" : $"{a} * {b}";
            case 147 when IsGl:
                return $"outerProduct({a}, {b})";
            case 148:
                return $"dot({a}, {b})";
            case >= 164 and <= 193:
                return Compare(d, a, b);
            case 134 or 135 or 137 or 138 or 194 or 195:
                var integer = Components(Def(d[2])[0]);
                bool unsigned = d.Op is 134 or 137 or 194;
                if (integer.Base != (unsigned ? "uint" : "int"))
                    throw Unsupported(d, "Mixed-sign division or shift");
                break;
        }
        string symbol = d.Op switch
        {
            128 or 129 => "+",
            130 or 131 => "-",
            132 or 133 or 142 or 143 => "*",
            134 or 135 or 136 => "/",
            137 or 138 => "%",
            194 or 195 => ">>",
            196 => "<<",
            197 => "|",
            198 => "^",
            199 => "&",
            _ => throw Unsupported(d, "Binary operator")
        };
        return $"{a} {symbol} {b}";
    }

    private string Compare(WordInstruction d, string a, string b)
    {
        var type = Def(d[0]);
        if (d.Op is >= 172 and <= 179)
        {
            var scalar = Components(Def(d[2])[0]).Base;
            if (scalar != (d.Op % 2 == 0 ? "uint" : "int"))
                throw Unsupported(d, "Mixed-sign comparison");
        }
        bool unordered = d.Op >= 180 && d.Op % 2 != 0;
        string symbol = d.Op switch
        {
            164 or 170 or 180 or 181 => "==",
            165 or 171 or 182 or 183 => "!=",
            166 => "||",
            167 => "&&",
            172 or 173 or 186 or 187 => ">",
            174 or 175 or 190 or 191 => ">=",
            176 or 177 or 184 or 185 => "<",
            178 or 179 or 188 or 189 => "<=",
            _ => throw Unsupported(d, "Comparison")
        };
        string Scalar(string x, string y)
        {
            string compare = $"{x} {symbol} {y}";
            if (unordered && d.Op != 183)
                return $"(isnan({x}) || isnan({y}) || {compare})";
            if (d.Op == 182)
                return $"(!isnan({x}) && !isnan({y}) && {compare})";
            return compare;
        }
        if (type.Op != 23)
            return Scalar(a, b);
        var components = new string[type[2]];
        for (int i = 0; i < components.Length; ++i)
            components[i] = Scalar($"{a}[{i}]", $"{b}[{i}]");
        return Construct(d[0], string.Join(", ", components));
    }

    private string SelectValue(WordInstruction d, string condition)
    {
        string yes = Value(d[3]), no = Value(d[4]);
        if (Def(Def(d[2])[0]).Op != 23)
            return $"{condition} ? {yes} : {no}";
        if (IsMetal)
            return $"select({no}, {yes}, {condition})";
        uint count = Def(d[0])[2];
        var values = new string[count];
        for (int i = 0; i < count; ++i)
            values[i] = $"{condition}[{i}] ? {yes}[{i}] : {no}[{i}]";
        return Construct(d[0], string.Join(", ", values));
    }

    private string Derivative(WordInstruction d, string a)
    {
        if (Stage != SpirvStage.Fragment || d.Op > 209 && (IsEs || IsMetal))
            throw Unsupported(d, "Derivative in this profile or stage");
        string op = ((d.Op - 207) % 3) switch
        {
            0 => IsGl ? "dFdx" : IsHlsl ? "ddx" : "dfdx",
            1 => IsGl ? "dFdy" : IsHlsl ? "ddy" : "dfdy",
            _ => "fwidth"
        };
        if (d.Op > 209)
        {
            if (IsHlsl && op == "fwidth") throw Unsupported(d, "Explicit fwidth granularity");
            op += d.Op <= 212 ? IsHlsl ? "_fine" : "Fine" : IsHlsl ? "_coarse" : "Coarse";
        }
        return $"{op}({a})";
    }

    // GLSL.std.450 revision 1, trigonometric, common, geometric and matrix functions.
    private string Extended(WordInstruction d)
    {
        var import = Def(d[2]);
        if (import.Op != 11 || import.Count != 5 || import[1] != 0x4C534C47 ||
            import[2] != 0x6474732E || import[3] != 0x3035342E || import[4] != 0)
            throw Unsupported(d, "Instruction set other than GLSL.std.450");
        if (d[3] is 79 or 80 or 81)
            return NumberRange(d);
        string arguments = Arguments(d, 4);
        string name = d[3] switch
        {
            1 => "round",
            2 => IsGl ? "roundEven" : IsMetal ? "rint" : "round",
            3 => "trunc",
            4 or 5 => "abs",
            6 or 7 => "sign",
            8 => "floor",
            9 => "ceil",
            10 => IsHlsl ? "frac" : "fract",
            11 => "radians",
            12 => "degrees",
            13 => "sin",
            14 => "cos",
            15 => "tan",
            16 => "asin",
            17 => "acos",
            18 => "atan",
            19 => "sinh",
            20 => "cosh",
            21 => "tanh",
            22 when !IsHlsl => "asinh",
            23 when !IsHlsl => "acosh",
            24 when !IsHlsl => "atanh",
            25 => IsGl ? "atan" : "atan2",
            26 => "pow",
            27 => "exp",
            28 => "log",
            29 => "exp2",
            30 => "log2",
            31 => "sqrt",
            32 => IsGl ? "inversesqrt" : "rsqrt",
            33 => "determinant",
            34 when IsGl => "inverse",
            37 or 38 or 39 => "min",
            40 or 41 or 42 => "max",
            43 or 44 or 45 => "clamp",
            46 => IsHlsl ? "lerp" : "mix",
            48 => "step",
            49 => "smoothstep",
            50 when IsHlsl && query.Program.Decoration(d[1], 42) == null => "mad",
            50 when !IsHlsl && !IsEs => "fma",
            53 when !IsEs300 => "ldexp",
            66 => "length",
            67 => "distance",
            68 => "cross",
            69 => "normalize",
            70 => "faceforward",
            71 => "reflect",
            72 => "refract",
            _ => throw Unsupported(d, $"GLSL.std.450 function {d[3]}")
        };
        return $"{name}({arguments})";
    }

    private bool wroteNumberFunctions;

    // GLSL.std.450 NMin, NMax and NClamp operate lane by lane, with a numeric operand
    // preferred to NaN. Inspect the IEEE bits even when the target enables fast math.
    private string NumberRange(WordInstruction d)
    {
        if (d.Count != (d[3] == 81 ? 7 : 6))
            throw Invalid(d, "Wrong operand count for numeric range operation.");
        var (scalar, width) = Components(d[0]);
        if (scalar != "float")
            throw Invalid(d, "Numeric range operands must be floating point.");
        for (int i = 4; i < d.Count; i++)
            if (Def(d[i])[0] != d[0])
                throw Invalid(d, "Numeric range operand and result types differ.");
        if (!wroteNumberFunctions)
        {
            wroteNumberFunctions = true;
            var bits = BitCast("float", "uint", 1, "x");
            types.AppendLine($"bool isNanBits(float x) {{ return ({bits} & 0x7fffffffu) > 0x7f800000u; }}");
            types.AppendLine("float numberMin(float a, float b) { return isNanBits(a) ? b : isNanBits(b) ? a : min(a, b); }");
            types.AppendLine("float numberMax(float a, float b) { return isNanBits(a) ? b : isNanBits(b) ? a : max(a, b); }");
        }
        string Lane(int operand, int index)
        {
            var value = Value(d[operand]);
            return width == 1 ? value : $"{value}[{index}]";
        }
        var lanes = new string[width];
        for (int i = 0; i < lanes.Length; ++i)
        {
            var pair = $"{Lane(4, i)}, {Lane(5, i)}";
            lanes[i] = d[3] switch
            {
                79 => $"numberMin({pair})",
                80 => $"numberMax({pair})",
                _ => $"numberMin(numberMax({pair}), {Lane(6, i)})"
            };
        }
        return width == 1 ? lanes[0] : Construct(d[0], string.Join(", ", lanes));
    }
}
