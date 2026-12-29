using System.Collections.Generic;

namespace AssetStudio.Shaders.SpirV;

internal sealed partial class SourceWriter
{
    // A DXBC temporary can hold both sampled colour and a condition derived
    // from a constant buffer. Track lanes up to the branch, never across a join.
    // No assumption about values from other invocations or writable descriptors.
    private bool UniformCondition(Block block)
    {
        uint condition = block.Body[^1][0];
        if (query.Constants.ContainsKey(condition)) return true;
        var masks = new Dictionary<uint, uint>();
        var locals = new Dictionary<uint, uint>();
        var addresses = new HashSet<uint>();
        foreach (var d in block.Body)
        {
            cancellation.ThrowIfCancellationRequested();
            switch (d.Op)
            {
                case 57 or 63 or 64:
                    locals.Clear();
                    break;
                case 62:
                    var root = Def(d[0]);
                    if (root.Op == 59 && root[2] == 7)
                        locals[d[0]] = Mask(d[1]);
                    else if (root.Op != 59)
                        locals.Clear();
                    break;
                case 65 or 66:
                    if (IsReadOnlyBase(d[2]) && UniformIndices(d))
                        addresses.Add(d[1]);
                    break;
                case 61:
                    masks[d[1]] = IsReadOnlyBase(d[2]) ? uint.MaxValue : locals.GetValueOrDefault(d[2]);
                    break;
                case 79:
                    uint split = Def(Def(d[2])[0])[2];
                    uint left = Mask(d[2]), right = Mask(d[3]), shuffled = 0;
                    for (int k = 4; k < d.Count && k < 8; ++k)
                    {
                        uint lane = d[k];
                        if (lane >= 8) continue;
                        uint bit = lane < split ? left >> (int)lane : right >> (int)(lane - split);
                        shuffled |= (bit & 1u) << (k - 4);
                    }
                    masks[d[1]] = shuffled;
                    break;
                case 80 when Def(d[0]).Op == 23:
                    masks[d[1]] = ConstructMask(d);
                    break;
                case 81 when d.Count == 4 && d[3] < 4 && Def(Def(d[2])[0]).Op == 23:
                    masks[d[1]] = (Mask(d[2]) & (1u << (int)d[3])) != 0 ? uint.MaxValue : 0;
                    break;
                case 83 or >= 109 and <= 115 or 126 or 127 or 156 or 157 or 168 or 200:
                    masks[d[1]] = Mask(d[2]);
                    break;
                case 124 when Components(d[0]).Count == Components(Def(d[2])[0]).Count:
                    masks[d[1]] = Mask(d[2]);
                    break;
                case 169:
                    masks[d[1]] = Mask(d[2]) & Mask(d[3]) & Mask(d[4]);
                    break;
                case >= 128 and <= 141 or >= 164 and <= 167 or >= 170 and <= 191 or >= 194 and <= 199:
                    masks[d[1]] = Mask(d[2]) & Mask(d[3]);
                    break;
            }
        }
        return (Mask(condition) & 1u) != 0;

        uint Mask(uint id)
        {
            if (masks.TryGetValue(id, out uint known)) return known;
            if (query.Constants.ContainsKey(id)) return uint.MaxValue;
            var value = Def(id);
            if (value.Op is 44 or 51 && Def(value[0]).Op == 23)
            {
                for (int i = 2; i < value.Count; i++)
                    if (!query.Constants.ContainsKey(value[i])) return 0;
                return uint.MaxValue;
            }
            return 0;
        }

        uint ConstructMask(WordInstruction d)
        {
            int offset = 0;
            uint result = 0;
            for (int i = 2; i < d.Count && offset < 4; i++)
            {
                int width = (int)Components(Def(d[i])[0]).Count;
                if (width > 4 - offset) return 0;
                result |= (Mask(d[i]) & ((1u << width) - 1)) << offset;
                offset += width;
            }
            return result;
        }

        bool IsReadOnlyBase(uint id)
        {
            if (addresses.Contains(id)) return true;
            var variable = Def(id);
            if (variable.Op != 59) return false;
            if (variable[2] == 9) return true;
            if (variable[2] != 2) return false;
            uint type = Def(variable[0])[2];
            return query.Program.Decoration(type, 2) != null && query.Program.Decoration(type, 3) == null;
        }

        bool UniformIndices(WordInstruction access)
        {
            for (int i = 3; i < access.Count; ++i)
                if ((Mask(access[i]) & 1u) == 0) return false;
            return true;
        }
    }
}
