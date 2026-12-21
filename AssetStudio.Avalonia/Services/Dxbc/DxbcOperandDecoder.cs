using System;
using System.IO;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal static class DxbcOperandDecoder
{
    internal static DxbcOperand ReadOperand(uint[] words, ref int cursor, int limit)
    {
        if (cursor >= limit)
        {
            throw new InvalidDataException("Truncated DXBC operand.");
        }

        uint token = words[cursor++];
        uint numCompCode = token & 0x3u;
        int compCount = numCompCode switch
        {
            0 => 0,
            1 => 1,
            2 => 4,
            _ => throw new InvalidDataException($"Unsupported DXBC operand component count code {numCompCode}.")
        };

        var selMode = DxbcOperandSelectionMode.Mask;
        byte writeMask = 0xF;
        byte swX = 0, swY = 1, swZ = 2, swW = 3;

        if (compCount == 4)
        {
            selMode = (DxbcOperandSelectionMode)((token >> 2) & 0x3u);
            switch (selMode)
            {
                case DxbcOperandSelectionMode.Mask:
                    writeMask = (byte)((token >> 4) & 0xFu);
                    break;
                case DxbcOperandSelectionMode.Swizzle:
                    swX = (byte)((token >> 4) & 0x3u);
                    swY = (byte)((token >> 6) & 0x3u);
                    swZ = (byte)((token >> 8) & 0x3u);
                    swW = (byte)((token >> 10) & 0x3u);
                    break;
                case DxbcOperandSelectionMode.Select1:
                    swX = swY = swZ = swW = (byte)((token >> 4) & 0x3u);
                    writeMask = (byte)(1 << swX);
                    break;
                default:
                    throw new InvalidDataException($"Unsupported DXBC operand selection mode {selMode}.");
            }
        }
        else if (compCount == 1)
        {
            writeMask = 1;
            swX = swY = swZ = swW = 0;
        }

        var opType = (DxbcOperandType)((token >> 12) & 0xFFu);
        int indexDim = (int)((token >> 20) & 0x3u);

        bool negate = false;
        bool abs = false;
        bool extended = (token & 0x80000000u) != 0;
        while (extended)
        {
            if (cursor >= limit)
            {
                throw new InvalidDataException("Truncated DXBC extended operand token.");
            }

            uint ext = words[cursor++];
            uint extType = ext & 0x3Fu;
            if (extType == 1)
            {
                uint mod = (ext >> 6) & 0xFFu;
                negate = (mod & 1u) != 0;
                abs = (mod & 2u) != 0;
            }
            extended = (ext & 0x80000000u) != 0;
        }

        uint[] immValues = [];
        if (opType == DxbcOperandType.Immediate32)
        {
            int count = compCount == 4 ? 4 : 1;
            if (cursor + count > limit)
            {
                throw new InvalidDataException("Truncated DXBC immediate32 operand.");
            }

            immValues = new uint[count];
            for (int i = 0; i < count; i++)
            {
                immValues[i] = words[cursor++];
            }
        }
        else if (opType == DxbcOperandType.Immediate64)
        {
            int count = compCount == 4 ? 4 : 2;
            if (cursor + count > limit)
            {
                throw new InvalidDataException("Truncated DXBC immediate64 operand.");
            }

            immValues = new uint[count];
            for (int i = 0; i < count; i++)
            {
                immValues[i] = words[cursor++];
            }
        }

        var indices = indexDim == 0 ? Array.Empty<DxbcOperandIndex>() : new DxbcOperandIndex[indexDim];
        for (int dim = 0; dim < indexDim; dim++)
        {
            uint rep = (token >> (22 + dim * 3)) & 0x7u;
            switch (rep)
            {
                case 0:
                    if (cursor >= limit)
                    {
                        throw new InvalidDataException("Truncated DXBC immediate operand index.");
                    }
                    indices[dim] = new DxbcOperandIndex(words[cursor++], null, IsRelative: false);
                    break;
                case 1:
                    if (cursor + 2 > limit)
                    {
                        throw new InvalidDataException("Truncated DXBC immediate64 operand index.");
                    }
                    indices[dim] = new DxbcOperandIndex(words[cursor], null, IsRelative: false);
                    cursor += 2;
                    break;
                case 2:
                {
                    var rel = ReadOperand(words, ref cursor, limit);
                    indices[dim] = new DxbcOperandIndex(0, rel, IsRelative: true);
                    break;
                }
                case 3:
                {
                    if (cursor >= limit)
                    {
                        throw new InvalidDataException("Truncated DXBC immediate+relative operand index.");
                    }
                    uint imm = words[cursor++];
                    var rel = ReadOperand(words, ref cursor, limit);
                    indices[dim] = new DxbcOperandIndex(imm, rel, IsRelative: true);
                    break;
                }
                case 4:
                {
                    if (cursor + 2 > limit)
                    {
                        throw new InvalidDataException("Truncated DXBC immediate64+relative operand index.");
                    }
                    uint imm = words[cursor];
                    cursor += 2;
                    var rel = ReadOperand(words, ref cursor, limit);
                    indices[dim] = new DxbcOperandIndex(imm, rel, IsRelative: true);
                    break;
                }
                default:
                    throw new InvalidDataException($"Unsupported DXBC operand index representation {rep}.");
            }
        }

        return new DxbcOperand(
            opType,
            compCount,
            selMode,
            writeMask,
            swX,
            swY,
            swZ,
            swW,
            indices,
            immValues,
            negate,
            abs);
    }
}
