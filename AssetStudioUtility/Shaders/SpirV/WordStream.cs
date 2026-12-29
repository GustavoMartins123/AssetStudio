using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio.Shaders.SpirV;

// SPIR-V 1.6, §§2.3, 2.4, 2.7 and 3.42. The index is proportional to the
// instructions actually present. The header bound is never an allocation size.
internal sealed partial class SpirvProgram
{
    private readonly FrozenDictionary<(uint, uint), string> memberNames;
    private readonly FrozenDictionary<(uint, uint?, uint), uint> annotations;
    private readonly WordInstruction? incomplete;

    private static ShaderResult<SpirvProgram> ReadModule(ReadOnlySpan<byte> bytes, CancellationToken cancellation)
    {
        ShaderTiming.Mark("read.begin");
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (bytes.Length < 20 || (bytes.Length & 3) != 0)
                throw Invalid("Truncated or misaligned SPIR-V stream.", bytes.Length / 4);
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (magic is not (0x07230203 or 0x03022307))
                throw Invalid("Invalid SPIR-V magic.", 0);
            bool reverse = BitConverter.IsLittleEndian != (magic == 0x07230203);
            var words = MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
            if (reverse)
                BinaryPrimitives.ReverseEndianness(words, words);
            return new(new SpirvProgram(words, cancellation));
        }
        catch (ShaderFault fault) { return new(fault.Issue); }
        catch (OperationCanceledException) { return new(new ShaderIssue(ShaderStatus.Cancelled, "Reading cancelled.")); }
        catch (OverflowException) { return new(new ShaderIssue(ShaderStatus.Limit, "SPIR-V address overflow.")); }
        finally { ShaderTiming.Mark("read.end"); }
    }

    private static ShaderFault Invalid(string message, int word, int? op = null) =>
        new(new ShaderIssue(ShaderStatus.Invalid, message, word, op));

    private SpirvProgram(uint[] words, CancellationToken token)
    {
        Version = words[1];
        Bound = words[3];
        if ((Version & 0xffff00ff) != 0x10000 || Version > 0x10600)
            throw Invalid("Unsupported SPIR-V version.", 1);
        if (Bound is 0 or > 0x3fffff)
            throw Invalid("Invalid ID bound.", 3);
        if (words[4] != 0)
            throw Invalid("Reserved schema word is non-zero.", 4);

        var entries = ImmutableArray.CreateBuilder<ShaderEntry>();
        var instructions = new List<WordInstruction>();
        var definitions = new Dictionary<uint, WordInstruction>();
        var functions = new Dictionary<uint, ShaderFunction>();
        var names = new Dictionary<uint, string>();
        var members = new Dictionary<(uint, uint), string>();
        var decorations = new Dictionary<(uint, uint?, uint), uint>();
        var groups = new List<WordInstruction>();
        var forward = new Dictionary<uint, WordInstruction>();
        int memoryModels = 0;
        int functionStart = -1;
        var identifiers = new HashSet<(uint, string)>();
        for (int start = 5; start < words.Length;)
        {
            token.ThrowIfCancellationRequested();
            int size = (int)(words[start] >> 16);
            int op = (ushort)words[start];
            if (size == 0 || size > words.Length - start)
                throw Invalid("Instruction extends beyond the module or has zero word count.", start, op);
            var i = new WordInstruction(start, op, words.AsMemory(start + 1, size - 1));
            start += size;
            var form = Shape(op);
            if (i.Count < form.Required || (form.Exact && i.Count != form.Required))
                throw Invalid($"Invalid operand count for opcode {op}.", i.Word, op);
            if (functionStart < 0 && op is 55 or 57 or >= 61 and <= 70 or >= 77 and <= 107 or
                >= 109 and <= 124 or >= 126 and <= 215 or >= 218 and <= 221 or 224 or 225 or
                >= 227 and <= 242 or >= 245 and <= 257 or >= 333 and <= 338 or 400 or 4416 or 5380)
                throw Invalid("Function instruction outside function.", i.Word, op);
            if (form.Result == -2) incomplete ??= i;
            if (form.Result >= 0)
            {
                uint id = i[form.Result];
                if (id == 0 || id >= Bound || !definitions.TryAdd(id, i))
                    throw Invalid($"Invalid or duplicate result ID %{id}.", i.Word, op);
            }
            instructions.Add(i);
            switch (op)
            {
                case 2 or 4 or 10 or 330: Literal(i, 0); break;
                case 3 when i.Count >= 4: Literal(i, 3); break;
                case 5: names[i[0]] = Literal(i, 1).Text; break;
                case 6: members[(i[0], i[1])] = Literal(i, 2).Text; break;
                case 7 or 11 or 31: Literal(i, 1); break;
                case 14: memoryModels++; break;
                case 17 when i[0] > 71 && i[0] is not (4427 or 4433 or 4434 or 4435 or 4436 or 4437 or 4439 or
                    4441 or 4442 or 4447 or 5013 or 5015 or 5055 or 5254 or 5301 or 5302 or 5303 or 5304 or 5305 or
                    5306 or 5307 or 5308 or 5309 or 5310 or 5311 or 5312 or 5345 or 5346 or 5347 or 5379):
                    incomplete ??= i;
                    break;
                case 15:
                    var (name, after) = Literal(i, 2, true);
                    if (!identifiers.Add((i[0], name)))
                        throw Invalid("Duplicate execution model and entry name.", i.Word, op);
                    if (Stage(i[0]) is { } stage)
                        entries.Add(new(name, stage, i[1], ImmutableArray.Create(i.Operands.Span[after..])));
                    else incomplete ??= i;
                    break;
                case 39:
                    if (!forward.TryAdd(i[0], i)) throw Invalid("Duplicate forward pointer.", i.Word, op);
                    break;
                case 54:
                    if (functionStart >= 0) throw Invalid("Nested function.", i.Word, op);
                    functionStart = instructions.Count - 1;
                    break;
                case 56:
                    if (functionStart < 0) throw Invalid("Unexpected function end.", i.Word, op);
                    uint function = instructions[functionStart][1];
                    functions.Add(function, new(function, ImmutableArray.Create(CollectionsMarshal.AsSpan(instructions)[functionStart..])));
                    functionStart = -1;
                    break;
                case 71 or 72:
                    int dec = op == 71 ? 1 : 2;
                    if (i[dec] is 1 or 6 or 7 or 11 or 30 or 31 or 32 or 33 or 34 or 35 or 43 or 44 && i.Count != dec + 2)
                        throw Invalid("Missing decoration operand.", i.Word, op);
                    AddDecoration(decorations, i[0], op == 71 ? null : i[1], i[dec], i.Count > dec + 1 ? i[dec + 1] : 1, i);
                    break;
                case 74 or 75: groups.Add(i); break;
            }
        }
        if (memoryModels != 1 || functionStart >= 0)
            throw Invalid("Missing or repeated memory model, or unterminated function.", words.Length);
        if (identifiers.Count == 0)
            throw Invalid("Shader module contains no entry points.", words.Length);
        Definitions = definitions.ToFrozenDictionary();
        Functions = functions.ToFrozenDictionary();
        Instructions = instructions.ToImmutableArray();
        Names = names.ToFrozenDictionary();
        memberNames = members.ToFrozenDictionary();
        Entries = entries.ToImmutable();
        IsPartial = incomplete.HasValue;
        foreach (var (id, declaration) in forward)
            if (Definition(id) is not { Op: 32 } pointer || pointer[1] != declaration[1])
                throw Invalid("Forward pointer storage mismatch.", declaration.Word, declaration.Op);
        ExpandGroups(groups, decorations, token);
        annotations = decorations.ToFrozenDictionary();
        Validate(forward, token);
    }

    private static SpirvStage? Stage(uint model) => model switch
    {
        0 => SpirvStage.Vertex, 1 => SpirvStage.Hull, 2 => SpirvStage.Domain,
        3 => SpirvStage.Geometry, 4 => SpirvStage.Fragment, 5 => SpirvStage.Compute, _ => null
    };

    private static (string Text, int Next) Literal(WordInstruction instruction, int index, bool followed = false)
    {
        var words = instruction.Operands.Span[index..];
        var bytes = MemoryMarshal.AsBytes(words);
        if (!BitConverter.IsLittleEndian)
        {
            var swapped = new uint[words.Length];
            BinaryPrimitives.ReverseEndianness(words, swapped);
            bytes = MemoryMarshal.AsBytes(swapped.AsSpan());
        }
        int end = bytes.IndexOf((byte)0);
        int used = end / 4 + 1;
        if (end < 0 || !followed && used != words.Length || bytes[end..(used * 4)].ContainsAnyExcept((byte)0))
            throw Invalid("Missing string terminator or invalid padding.", instruction.Word, instruction.Op);
        try { return (new UTF8Encoding(false, true).GetString(bytes[..end]), index + used); }
        catch (DecoderFallbackException) { throw Invalid("Malformed UTF-8.", instruction.Word, instruction.Op); }
    }

    private static void AddDecoration(Dictionary<(uint, uint?, uint), uint> target, uint id, uint? member,
        uint code, uint value, WordInstruction at)
    {
        var key = (id, member, code);
        if (!target.TryAdd(key, value) && target[key] != value)
            throw Invalid($"Conflicting decoration {code} on %{id}.", at.Word, at.Op);
    }

    private void ExpandGroups(List<WordInstruction> groups, Dictionary<(uint, uint?, uint), uint> table, CancellationToken token)
    {
        if (groups.Count == 0) return;
        var byGroup = table.ToLookup(x => x.Key.Item1);
        foreach (var i in groups)
        {
            token.ThrowIfCancellationRequested();
            int step = i.Op == 74 ? 1 : 2;
            if (Definition(i[0]).Op != 73 || (i.Count - 1) % step != 0)
                throw Invalid("Malformed decoration group.", i.Word, i.Op);
            for (int j = 1; j < i.Count; j += step)
                foreach (var a in byGroup[i[0]])
                    AddDecoration(table, i[j], step == 1 ? null : i[j + 1], a.Key.Item3, a.Value, i);
        }
    }

    private uint? FindDecoration(uint id, uint code, uint? member) =>
        annotations.TryGetValue((id, member, code), out var value) ? value : null;

    // Required operands, result ID position (-1 for no result, -2 for inspection only), fixed length.
    private static (int Required, int Result, bool Exact) Shape(int op) => op switch
    {
        0 or 56 or 218 or 219 or 252 or 253 or 255 or 317 or 4416 or 5380 => (0, -1, true),
        1 or 46 or 41 or 42 or 48 or 49 or 55 => (2, 1, true),
        2 or 4 or 10 or 330 => (1, -1, false),
        3 or 5 or 16 or 71 or 74 or 331 => (2, -1, false),
        6 or 15 or 72 or 75 => (3, -1, false),
        7 or 11 => (2, 0, false), 8 => (3, -1, true), 12 => (4, 1, false),
        14 or 39 or 247 or 225 => (2, -1, true),
        17 or 220 or 221 or 249 or 254 => (1, -1, true),
        19 or 20 or 26 or 73 or 248 => (1, 0, true),
        21 or 23 or 24 or 28 or 32 => (3, 0, true),
        22 or 27 or 29 => (2, 0, true),
        25 => (8, 0, false), 30 => (1, 0, false), 31 or 33 => (2, 0, false),
        43 or 50 or 52 or 57 or 59 or 61 or 80 => (3, 1, false),
        44 or 51 => (2, 1, false), 54 => (4, 1, true),
        62 or 63 or 251 => (2, -1, false),
        64 or 99 or 246 or 250 => (3, -1, false),
        65 or 66 => (3, 1, false),
        67 or 70 or 81 => (4, 1, false),
        68 or 77 or 86 or 103 => (4, 1, true),
        78 or 169 or 202 or 203 => (5, 1, true),
        79 or 82 => (5, 1, false),
        83 or 84 or 100 or 101 or 102 or 104 or 106 or 107 or >= 109 and <= 122 or 124 or 126 or 127 or 400
            or >= 154 and <= 160 or 168 or 200 or 204 or 205 or >= 207 and <= 215 => (3, 1, true),
        87 or 91 or 95 or 98 => (4, 1, false),
        88 or 89 or 92 or 93 or 96 or 97 => (5, 1, false),
        90 or 94 => (6, 1, false),
        105 or >= 128 and <= 152 or >= 161 and <= 167 or >= 170 and <= 191 or >= 194 and <= 199 => (4, 1, true),
        201 => (6, 1, true), 224 => (3, -1, true), 227 or 232 or 233 => (5, 1, true),
        228 => (4, -1, true), 229 or >= 234 and <= 242 => (6, 1, true),
        230 or 231 => (8, 1, true), 245 => (4, 1, false), 256 or 257 => (2, -1, true),
        333 => (3, 1, true), 334 or 335 or 336 or 338 => (4, 1, true), 337 => (5, 1, true),
        _ => (0, -2, false)
    };
}
