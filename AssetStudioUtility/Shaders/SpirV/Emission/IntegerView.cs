using System;
using System.Collections.Generic;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    // SPIR-V 1.6 OpBitcast preserves the bits of each lane. FXC can flush a
    // subnormal even in asint(asfloat(bits)). Keep known lanes in integer space
    // across copies and shuffles. Dynamic lanes still read their original SSA value.
    private string? IntegerView(uint id, string value, string targetType, uint width)
    {
        if (width is < 1 or > 4) throw Invalid(Def(id), "Invalid bitcast vector width.");
        string[]? lanes = null;
        for (uint lane = 0; lane < width; ++lane)
        {
            if (IntegerLane(id, lane) is not { } exact) continue;
            lanes ??= new string[width];
            lanes[lane] = exact;
        }
        if (lanes == null) return null;
        for (int i = 0; i < lanes.Length; ++i)
            lanes[i] ??= $"asuint({value}[{i}])";
        string raw = width == 1 ? lanes[0] : $"uint{width}({string.Join(", ", lanes)})";
        return targetType == "int" ? $"asint({raw})" : raw;
    }

    private string? IntegerLane(uint id, uint lane, bool literalsOnly = false)
    {
        int before = int.MaxValue;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var d = Def(id);
            if (d.Word >= before) return null;
            before = d.Word;
            switch (d.Op)
            {
                case 43 or 50 or 52 when lane == 0 && Def(d[0]).Op == 22:
                    var bits = checked((uint)query.Constant(id));
                    return float.IsSubnormal(BitConverter.UInt32BitsToSingle(bits)) ? $"0x{bits:X8}u" : null;
                case 44 or 51 or 80 when Def(d[0]).Op == 23 && lane < d.Count - 2:
                    if (d.Count - 2 != Def(d[0])[2]) return null;
                    id = d[(int)lane + 2];
                    lane = 0;
                    break;
                case 61 when !literalsOnly && LocalStore(d) is { } stored:
                    id = stored;
                    break;
                case 79 when lane < d.Count - 4:
                    lane = d[(int)lane + 4];
                    var vector = Def(Def(d[2])[0]);
                    if (vector.Op != 23 || lane == uint.MaxValue) return null;
                    id = lane < vector[2] ? d[2] : d[3];
                    if (lane >= vector[2]) lane -= vector[2];
                    break;
                case 81 when d.Count == 4 && lane == 0:
                    lane = d[3];
                    id = d[2];
                    break;
                case 83:
                    id = d[2];
                    break;
                case 124 when !literalsOnly:
                    var origin = Components(Def(d[2])[0]);
                    if (origin.Base is not ("uint" or "int") || lane >= origin.Count) return null;
                    string raw = Value(d[2]) + (origin.Count == 1 ? "" : $"[{lane}]");
                    return origin.Base == "int" ? $"asuint({raw})" : raw;
                default:
                    return null;
            }
        }
    }

    private Dictionary<uint, Block>? localBlocks;
    private readonly Dictionary<uint, Block> readSites = [];
    private readonly Dictionary<(uint Block, uint Pointer), WordInstruction> lastStores = [];
    private readonly Dictionary<uint, uint?> reachingValues = [];
    private readonly HashSet<uint> escaped = [];

    // Only direct, ordinary Function memory accesses are transparent. A pointer
    // used by a call, access chain, copy or atomic cannot participate.
    private void IndexLocalStores(Dictionary<uint, Block> blocks)
    {
        readSites.Clear();
        lastStores.Clear();
        reachingValues.Clear();
        escaped.Clear();
        localBlocks = blocks;
        foreach (var b in blocks.Values)
        {
            foreach (var d in b.Body)
            {
                cancellation.ThrowIfCancellationRequested();
                if (d.Op == 62 && d.Count == 2)
                    lastStores[(b.Id, d[0])] = d;
                else if (d.Op == 61 && d.Count == 3)
                {
                    if (lastStores.TryGetValue((b.Id, d[2]), out var stored))
                        reachingValues[d[1]] = stored[1];
                    else
                        readSites[d[1]] = b;
                }
                else if (d.Op is 57 or 61 or 62 or 63 or 65 or 66 or 83 or >= 227 and <= 242)
                    foreach (uint operand in d.Operands.Span)
                        escaped.Add(operand);
            }
        }
    }

    // Walk backwards until each path reaches a store. A single reaching store
    // proves the value survives across a loop that never writes the variable.
    private uint? LocalStore(WordInstruction load)
    {
        var pointer = Def(load[2]);
        if (pointer.Op != 59 || pointer[2] != 7 || escaped.Contains(load[2])) return null;
        if (reachingValues.TryGetValue(load[1], out var known)) return known;
        if (!readSites.TryGetValue(load[1], out var site)) return null;
        WordInstruction? selected = null;
        bool conflict = false;
        bool subnormal = false;
        var pending = new Stack<Block>();
        var visited = new HashSet<uint>();
        pending.Push(site);
        while (pending.TryPop(out var b))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!visited.Add(b.Id)) continue;
            if (b.Incoming.Count == 0) conflict = true;
            foreach (var predecessor in b.Incoming)
            {
                if (!lastStores.TryGetValue((predecessor, load[2]), out var store))
                    pending.Push(localBlocks![predecessor]);
                else
                {
                    conflict |= selected is { } existing && store.Word != existing.Word;
                    for (uint i = 0; i < Components(load[0]).Count && !subnormal; i++)
                        subnormal = IntegerLane(store[1], i, literalsOnly: true) != null;
                    selected = store;
                }
            }
        }
        if (conflict && subnormal)
            throw Unsupported(load, "Subnormal bits from different local stores in Shader Model 5");
        return reachingValues[load[1]] = conflict ? null : selected?[1];
    }
}
