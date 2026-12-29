using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace AssetStudio.Tests.Shaders.SpirV;

internal sealed class SampleWords(uint bound, uint version = 0x00010300)
{
    private readonly List<uint> words = [0x07230203, version, 0, bound, 0];

    internal void Op(ushort opcode, params uint[] operands)
    {
        words.Add(((uint)operands.Length + 1) << 16 | opcode);
        words.AddRange(operands);
    }

    internal void Entry(uint model, uint id, string name, params uint[] interfaces)
    {
        var text = Encoding.UTF8.GetBytes(name + "\0");
        var data = new uint[2 + (text.Length + 3) / 4 + interfaces.Length];
        data[0] = model;
        data[1] = id;
        for (int n = 0; n < text.Length; n++) data[2 + n / 4] |= (uint)text[n] << ((n % 4) * 8);
        interfaces.CopyTo(data, data.Length - interfaces.Length);
        Op(15, data);
    }

    internal byte[] Bytes()
    {
        byte[] result = new byte[words.Count * 4];
        for (int n = 0; n < words.Count; n++) BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(n * 4), words[n]);
        return result;
    }
}

internal static class ShaderSamples
{
    internal static byte[] EarlyReturns()
    {
        var w = Start(15);
        w.Entry(4, 10, "split", 6);
        w.Op(16, 10, 7);
        w.Op(71, 6, 30, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 3, 32);
        w.Op(20, 4);
        w.Op(32, 5, 3, 3);
        w.Op(59, 5, 6, 3);
        w.Op(43, 3, 7, 0x3f800000);
        w.Op(43, 3, 8, 0x3f000000);
        w.Op(41, 4, 9);
        w.Op(54, 1, 10, 0, 2);
        w.Op(248, 11);
        w.Op(247, 14, 0);
        w.Op(250, 9, 12, 13);
        w.Op(248, 12);
        w.Op(62, 6, 7);
        w.Op(253);
        w.Op(248, 13);
        w.Op(62, 6, 8);
        w.Op(253);
        w.Op(248, 14);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }

    internal static byte[] WorkgroupConstant()
    {
        var w = Start(12);
        w.Entry(5, 8, "left");
        w.Entry(5, 10, "right");
        w.Op(16, 8, 17, 1, 1, 1);
        w.Op(16, 10, 17, 1, 1, 1);
        w.Op(71, 5, 1, 0);
        w.Op(71, 7, 11, 25);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(21, 3, 32, 0);
        w.Op(23, 4, 3, 3);
        w.Op(50, 3, 5, 4);
        w.Op(43, 3, 6, 1);
        w.Op(51, 4, 7, 5, 6, 6);
        foreach (uint function in new uint[] { 8, 10 })
        {
            w.Op(54, 1, function, 0, 2);
            w.Op(248, function + 1);
            w.Op(253);
            w.Op(56);
        }
        return w.Bytes();
    }

    private static SampleWords Start(uint bound, uint version = 0x10300)
    {
        var b = new SampleWords(bound, version);
        b.Op(17, 1);
        b.Op(14, 0, 1);
        return b;
    }

    internal static byte[] Position()
    {
        var b = Start(12);
        b.Entry(0, 8, "main", 6, 7);
        b.Op(71, 6, 30, 0);
        b.Op(71, 7, 11, 0);
        b.Op(19, 1);
        b.Op(33, 2, 1);
        b.Op(22, 3, 32);
        b.Op(23, 4, 3, 4);
        b.Op(32, 5, 1, 4);
        b.Op(59, 5, 6, 1);
        b.Op(32, 10, 3, 4);
        b.Op(59, 10, 7, 3);
        b.Op(54, 1, 8, 0, 2);
        b.Op(248, 9);
        b.Op(61, 4, 11, 6);
        b.Op(62, 7, 11);
        b.Op(253);
        b.Op(56);
        return b.Bytes();
    }

    internal static byte[] Colors()
    {
        var b = Start(14);
        b.Entry(4, 12, "main", 6, 7);
        b.Op(16, 12, 7);
        b.Op(71, 6, 30, 0);
        b.Op(71, 7, 30, 2);
        b.Op(19, 1);
        b.Op(33, 2, 1);
        b.Op(22, 3, 32);
        b.Op(23, 4, 3, 4);
        b.Op(32, 5, 3, 4);
        b.Op(59, 5, 6, 3);
        b.Op(59, 5, 7, 3);
        b.Op(43, 3, 8, 0);
        b.Op(43, 3, 9, 0x3f800000);
        b.Op(44, 4, 10, 9, 8, 8, 9);
        b.Op(44, 4, 11, 8, 9, 8, 9);
        b.Op(54, 1, 12, 0, 2);
        b.Op(248, 13);
        b.Op(62, 6, 10);
        b.Op(62, 7, 11);
        b.Op(253);
        b.Op(56);
        return b.Bytes();
    }

    internal static byte[] Kernel()
    {
        var b = Start(23);
        b.Entry(5, 15, "main", 6);
        b.Op(16, 15, 17, 1, 1, 1);
        b.Op(71, 6, 11, 28);
        b.Op(71, 7, 6, 4);
        b.Op(71, 8, 2);
        b.Op(72, 8, 0, 35, 0);
        b.Op(71, 10, 34, 0);
        b.Op(71, 10, 33, 0);
        b.Op(19, 1);
        b.Op(33, 2, 1);
        b.Op(21, 3, 32, 0);
        b.Op(23, 4, 3, 3);
        b.Op(32, 5, 1, 4);
        b.Op(59, 5, 6, 1);
        b.Op(29, 7, 3);
        b.Op(30, 8, 7);
        b.Op(32, 9, 12, 8);
        b.Op(59, 9, 10, 12);
        b.Op(32, 11, 12, 3);
        b.Op(43, 3, 12, 0);
        b.Op(43, 3, 13, 1);
        b.Op(43, 3, 14, 3);
        b.Op(54, 1, 15, 0, 2);
        b.Op(248, 16);
        b.Op(61, 4, 17, 6);
        b.Op(81, 3, 18, 17, 0);
        b.Op(65, 11, 19, 10, 12, 18);
        b.Op(61, 3, 20, 19);
        b.Op(132, 3, 21, 20, 14);
        b.Op(128, 3, 22, 21, 13);
        b.Op(62, 19, 22);
        b.Op(253);
        b.Op(56);
        return b.Bytes();
    }

    internal static byte[] Specialized()
    {
        var b = Start(22, 0x10600);
        b.Entry(5, 12, "first", 10);
        b.Entry(5, 14, "second", 17);
        b.Op(331, 12, 38, 4, 5, 5);
        b.Op(16, 14, 17, 2, 1, 1);
        b.Op(71, 4, 1, 0);
        b.Op(71, 7, 6, 4);
        b.Op(71, 8, 2);
        b.Op(72, 8, 0, 35, 0);
        b.Op(71, 10, 34, 0);
        b.Op(71, 10, 33, 0);
        b.Op(71, 17, 34, 1);
        b.Op(71, 17, 33, 0);
        b.Op(19, 1);
        b.Op(33, 2, 1);
        b.Op(21, 3, 32, 0);
        b.Op(50, 3, 4, 4);
        b.Op(43, 3, 5, 1);
        b.Op(52, 3, 6, 132, 4, 5);
        b.Op(28, 7, 3, 6);
        b.Op(30, 8, 7);
        b.Op(32, 9, 12, 8);
        b.Op(59, 9, 10, 12);
        b.Op(59, 9, 17, 12);
        b.Op(32, 11, 12, 3);
        b.Op(43, 3, 16, 0);
        foreach (var (function, buffer, address) in new[] { (12u, 10u, 18u), (14u, 17u, 19u) })
        {
            b.Op(54, 1, function, 0, 2);
            b.Op(248, function + 1);
            b.Op(65, 11, address, buffer, 16, 16);
            b.Op(62, address, 5);
            b.Op(253);
            b.Op(56);
        }
        return b.Bytes();
    }
}
