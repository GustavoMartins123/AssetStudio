using System;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class StructuredLoopTests
{
    [Theory]
    [InlineData(2, 1)]
    [InlineData(8, 1)]
    [InlineData(8, 64)]
    public void SeparateLoopsKeepTheirOwnExitAndBackEdge(int loops, int products)
    {
        var module = SpirvProgram.Read(RepeatedProduct(loops, products)).Value;
        var query = module.Select("product", SpirvStage.Fragment).Value;
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            var text = query.Emit(target).Value.Text;
            Assert.DoesNotContain("activeBlock", text, StringComparison.Ordinal);
            Assert.Equal(loops, Count(target == ShaderTarget.Hlsl ? "[loop] while (true)" : "for (;;)", text));
            Assert.Equal(loops, Count("break;", text));
            Assert.Equal(loops, Count("continue;", text));
            Assert.Equal(loops, Count(" + 1u;", text));
            Assert.Equal(loops * products, Count(" * v18;", text));
            Assert.Equal(loops * 2, Count(" = edge", text));
        }
    }

    private static int Count(string expression, string text)
        => text.Split(expression, StringSplitOptions.None).Length - 1;

    // SPIR-V 1.3. Each loop multiplies every lane by the input twice per product.
    // With two loops, one product and a lane of 0.5 the exact result is 1/32.
    internal static byte[] RepeatedProduct(int loops, int products)
    {
        var w = new SampleWords(checked((uint)(20 + loops * (9 + products))));
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(4, 15, "product", 9, 10);
        w.Op(16, 15, 7);
        w.Op(71, 9, 30, 0);
        w.Op(71, 10, 30, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(20, 3);
        w.Op(21, 4, 32, 0);
        w.Op(22, 5, 32);
        w.Op(23, 6, 5, 4);
        w.Op(32, 7, 1, 6);
        w.Op(32, 8, 3, 6);
        w.Op(59, 7, 9, 1);
        w.Op(59, 8, 10, 3);
        w.Op(43, 4, 11, 0);
        w.Op(43, 4, 12, 1);
        w.Op(43, 4, 13, 2);
        w.Op(32, 14, 7, 6);
        w.Op(54, 1, 15, 0, 2);
        w.Op(248, 16);
        w.Op(59, 14, 17, 7);
        w.Op(61, 6, 18, 9);
        w.Op(62, 17, 18);
        uint before = 16, id = 19;
        for (int i = 0; i < loops; i++)
        {
            uint header = id++, check = id++, body = id++, increment = id++, end = id++;
            uint counter = id++, next = id++, done = id++, value = id++;
            w.Op(249, header);
            w.Op(248, header);
            w.Op(245, 4, counter, 11, before, next, increment);
            w.Op(246, end, increment, 0);
            w.Op(249, check);
            w.Op(248, check);
            w.Op(174, 3, done, counter, 13);
            w.Op(247, body, 0);
            w.Op(250, done, end, body);
            w.Op(248, body);
            w.Op(61, 6, value, 17);
            for (int n = 0; n < products; n++)
            {
                w.Op(133, 6, id, value, 18);
                value = id++;
            }
            w.Op(62, 17, value);
            w.Op(249, increment);
            w.Op(248, increment);
            w.Op(128, 4, next, counter, 12);
            w.Op(249, header);
            w.Op(248, end);
            before = end;
        }
        w.Op(61, 6, id, 17);
        w.Op(62, 10, id);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }
}
