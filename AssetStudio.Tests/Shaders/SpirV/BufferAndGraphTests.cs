using System;
using System.Buffers.Binary;
using System.Linq;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class BufferAndGraphTests
{
    private static SampleWords Module(uint bound)
    {
        var w = new SampleWords(bound);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(5, 3, "measure");
        w.Op(16, 3, 17, 1, 1, 1);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        return w;
    }

    private static byte[] Finish(SampleWords w)
    {
        w.Op(54, 1, 3, 0, 2);
        w.Op(248, 4);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }

    [Fact]
    public void DistinguishesMatrixEndTailPaddingAndNestedArrayStride()
    {
        var w = Module(17);
        w.Op(71, 13, 2);
        w.Op(71, 12, 6, 32);
        w.Op(72, 11, 0, 35, 0);
        w.Op(72, 11, 1, 35, 16);
        w.Op(72, 13, 0, 35, 0);
        w.Op(72, 13, 0, 4);
        w.Op(72, 13, 0, 7, 16);
        w.Op(72, 13, 1, 35, 64);
        w.Op(72, 13, 2, 35, 144);
        w.Op(73, 16);
        w.Op(71, 16, 34, 0);
        w.Op(71, 16, 33, 2);
        w.Op(74, 16, 15);
        w.Op(22, 5, 32);
        w.Op(23, 6, 5, 3);
        w.Op(24, 7, 6, 2);
        w.Op(21, 8, 32, 0);
        w.Op(43, 8, 9, 2);
        w.Op(23, 10, 5, 4);
        w.Op(30, 11, 10, 5);
        w.Op(28, 12, 11, 9);
        w.Op(30, 13, 7, 12, 5);
        w.Op(32, 14, 2, 13);
        w.Op(59, 14, 15, 2);
        var query = SpirvProgram.Read(Finish(w)).Value.Select("measure", null).Value;
        var resource = Assert.Single(query.Interface.Resources);
        Assert.Equal(0u, resource.Set);
        Assert.Equal(2u, resource.Binding);
        var shape = resource.Layout!;
        Assert.Equal(148ul, shape.End);
        Assert.Equal(160ul, shape.AlignedSize);
        Assert.Equal(148ul, shape.MinimumSize);
        var matrix = shape.Fields[0];
        Assert.True(matrix.RowMajor);
        Assert.Equal(40ul, matrix.Size);
        var array = shape.Fields[1];
        Assert.Equal(52ul, array.Size);
        Assert.Equal(32ul, array.ArrayStride);
        byte[] buffer = new byte[160];
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(4), 3.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(32), -7.25f);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(80), 11.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(112), -12.5f);
        float Read(ulong offset) => BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan((int)offset));
        Assert.Equal(3.5f, Read(matrix.Offset + sizeof(float)));
        Assert.Equal(-7.25f, Read(matrix.Offset + 2 * matrix.MatrixStride!.Value));
        ulong field = array.Offset + array.Members[1].Offset;
        Assert.Equal(11.5f, Read(field));
        Assert.Equal(-12.5f, Read(field + array.ArrayStride!.Value));
    }

    [Fact]
    public void LegalForwardPointersAndDeepTypesAreResolvedWithoutRecursiveWalks()
    {
        var w = Module(9);
        w.Op(39, 7, 7);
        w.Op(30, 6, 7);
        w.Op(32, 7, 7, 6);
        Assert.True(SpirvProgram.Read(Finish(w)).IsSuccess);
        var cycle = Module(9);
        cycle.Op(30, 6, 7);
        cycle.Op(30, 7, 6);
        Assert.Equal(ShaderStatus.Invalid, SpirvProgram.Read(Finish(cycle)).Error!.Status);
        const uint depth = 20000;
        var deep = Module(depth + 7);
        deep.Op(21, 5, 32, 0);
        for (uint id = 6; id <= depth + 5; id++) deep.Op(30, id, id - 1);
        Assert.True(SpirvProgram.Read(Finish(deep)).IsSuccess);
    }

    [Fact]
    public void EntryModelDisambiguatesIdenticalNamesAndDepthIsNotAColor()
    {
        var w = new SampleWords(12);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(0, 3, "same");
        w.Entry(4, 5, "same", 9);
        w.Op(16, 5, 7);
        w.Op(16, 5, 12);
        w.Op(71, 9, 11, 22);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 7, 32);
        w.Op(32, 8, 3, 7);
        w.Op(59, 8, 9, 3);
        w.Op(43, 7, 10, 0x3f000000);
        w.Op(54, 1, 5, 0, 2);
        w.Op(248, 6);
        w.Op(62, 9, 10);
        w.Op(253);
        w.Op(56);
        var module = SpirvProgram.Read(Finish(w)).Value;
        Assert.Equal(ShaderStatus.Ambiguous, module.Select("same", null).Error!.Status);
        Assert.Empty(module.Select("same", SpirvStage.Vertex).Value.Interface.Outputs);
        var pixel = module.Select("same", SpirvStage.Fragment).Value;
        var depth = Assert.Single(pixel.Interface.Outputs);
        Assert.Equal(22u, depth.BuiltIn);
        Assert.Null(depth.Location);
        Assert.Contains("SV_Depth", pixel.Emit(ShaderTarget.Hlsl).Value.Text);
    }
}
