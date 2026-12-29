using System;
using System.Diagnostics;
using System.Linq;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class StageCoverageTests
{
    private static SampleWords Begin(uint model, params uint[] capabilities)
    {
        var words = new SampleWords(40);
        words.Op(17, 1);
        foreach (uint capability in capabilities) words.Op(17, capability);
        words.Op(14, 0, 1);
        words.Entry(model, 30, "test");
        if (model == 5) words.Op(16, 30, 17, 1, 1, 1);
        return words;
    }

    private static void Function(SampleWords words)
    {
        words.Op(19, 28);
        words.Op(33, 29, 28);
        words.Op(54, 28, 30, 0, 29);
        words.Op(248, 31);
    }

    private static ShaderQuery Finish(SampleWords words)
    {
        words.Op(253);
        words.Op(56);
        return SpirvProgram.Read(words.Bytes()).Value.Select("test", null).Value;
    }

    [Fact]
    public void GeometryStreamEmitsOnlyExplicitVerticesAndPrimitiveEnd()
    {
        var w = Begin(3, 2);
        w.Op(16, 30, 22);
        w.Op(16, 30, 0, 1);
        w.Op(16, 30, 29);
        w.Op(16, 30, 26, 3);
        Function(w);
        w.Op(218);
        w.Op(218);
        w.Op(218);
        w.Op(219);
        var q = Finish(w);
        string source = q.Emit(ShaderTarget.Glsl).Value.Text;
        Assert.Contains("layout(triangles) in;", source, StringComparison.Ordinal);
        Assert.Contains("layout(max_vertices = 3) out;", source, StringComparison.Ordinal);
        Assert.Equal(3, source.Split("EmitVertex();").Length - 1);
        Assert.Contains("EndPrimitive();", source, StringComparison.Ordinal);
        Assert.Equal(ShaderStatus.Unsupported, q.Emit(ShaderTarget.Hlsl).Error!.Status);
    }

    [Fact]
    public void TessellationDistinguishesControlAndEvaluationModes()
    {
        var control = Begin(1, 3);
        control.Op(16, 30, 26, 4);
        Function(control);
        Assert.Contains("layout(vertices = 4) out;", Finish(control).Emit(ShaderTarget.Glsl).Value.Text, StringComparison.Ordinal);
        var domain = Begin(2, 3);
        domain.Op(16, 30, 24);
        domain.Op(16, 30, 2);
        domain.Op(16, 30, 5);
        Function(domain);
        string source = Finish(domain).Emit(ShaderTarget.Glsl).Value.Text;
        Assert.Contains("layout(quads) in;", source, StringComparison.Ordinal);
        Assert.Contains("layout(fractional_even_spacing) in;", source, StringComparison.Ordinal);
        Assert.Contains("layout(ccw) in;", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(16, false, "uint16_t", 22)]
    [InlineData(16, true, "float16_t", 9)]
    [InlineData(64, false, "uint64_t", 11)]
    [InlineData(64, true, "double", 10)]
    public void DesktopExplicitWidthsDoNotNarrow(int width, bool floating, string expected, int capability)
    {
        var w = Begin(5, (uint)capability);
        if (floating) w.Op(22, 1, (uint)width);
        else w.Op(21, 1, (uint)width, 0);
        if (width == 64) w.Op(43, 1, 2, 1, 0x3ff00000);
        else w.Op(43, 1, 2, 0x3c00);
        Function(w);
        w.Op((ushort)(floating ? 129 : 128), 1, 3, 2, 2);
        var q = Finish(w);
        string gl = q.Emit(ShaderTarget.Glsl).Value.Text;
        Assert.Contains(expected + " v3;", gl, StringComparison.Ordinal);
        Assert.Contains(width == 64 ? "3FF00000" : "3C00", gl, StringComparison.Ordinal);
        Assert.Equal(ShaderStatus.Unsupported, q.Emit(ShaderTarget.Hlsl).Error!.Status);
        Assert.Equal(ShaderStatus.Unsupported, q.Emit(ShaderTarget.GlslEs).Error!.Status);
    }

    [Fact]
    public void SubgroupVotesRetainScopeAndRejectIncompatibleProfiles()
    {
        var w = Begin(5, 61, 62, 64);
        w.Op(21, 1, 32, 0);
        w.Op(43, 1, 2, 3);
        w.Op(20, 3);
        Function(w);
        w.Op(333, 3, 4, 2);
        w.Op(335, 3, 5, 2, 4);
        w.Op(338, 3, 6, 2, 5);
        var q = Finish(w);
        string gl = q.Emit(ShaderTarget.Glsl).Value.Text;
        Assert.Contains("subgroupAny(v4)", gl, StringComparison.Ordinal);
        Assert.Contains("subgroupBroadcastFirst(v5)", gl, StringComparison.Ordinal);
        Assert.Contains("#extension GL_KHR_shader_subgroup_vote : require", gl, StringComparison.Ordinal);
        Assert.Equal(333, q.Emit(ShaderTarget.GlslEs).Error!.Opcode);
    }

    [Fact]
    public void CompareExchangePreservesComparatorAndReplacementOrder()
    {
        var w = Begin(5);
        w.Op(21, 1, 32, 0);
        w.Op(32, 2, 4, 1);
        w.Op(59, 2, 3, 4);
        w.Op(43, 1, 4, 2);
        w.Op(43, 1, 5, 0);
        w.Op(43, 1, 6, 7);
        w.Op(43, 1, 7, 26);
        w.Op(43, 1, 8, 0x108);
        Function(w);
        w.Op(224, 4, 4, 8);
        w.Op(230, 1, 9, 3, 4, 5, 5, 7, 6);
        var q = Finish(w);
        var hlsl = q.Emit(ShaderTarget.Hlsl).Value.Text;
        Assert.Contains("GroupMemoryBarrierWithGroupSync();", hlsl, StringComparison.Ordinal);
        Assert.Contains(", 7u, 26u, v9);", hlsl, StringComparison.Ordinal);
        Assert.Contains(", 7u, 26u);", q.Emit(ShaderTarget.Glsl).Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheUniformLaneCanGuardADerivative()
    {
        foreach (uint lane in new uint[] { 0, 3 })
        {
            var w = new SampleWords(40);
            w.Op(17, 1);
            w.Op(14, 0, 1);
            w.Entry(4, 30, "test", 5);
            w.Op(16, 30, 7);
            w.Op(71, 5, 30, 0);
            w.Op(22, 1, 32);
            w.Op(23, 2, 1, 4);
            w.Op(20, 3);
            w.Op(32, 4, 1, 2);
            w.Op(59, 4, 5, 1);
            w.Op(32, 6, 7, 2);
            w.Op(43, 1, 7, 0x3f800000);
            w.Op(44, 2, 8, 7, 7, 7, 7);
            Function(w);
            w.Op(59, 6, 9, 7);
            w.Op(61, 2, 10, 5);
            w.Op(79, 2, 11, 10, 8, 0, 1, 2, 7);
            w.Op(62, 9, 11);
            w.Op(61, 2, 12, 9);
            w.Op(81, 1, 13, 12, lane);
            w.Op(180, 3, 14, 13, 7);
            w.Op(247, 34, 0);
            w.Op(250, 14, 32, 33);
            w.Op(248, 32);
            w.Op(207, 2, 15, 10);
            w.Op(249, 34);
            w.Op(248, 33);
            w.Op(249, 34);
            w.Op(248, 34);
            var q = Finish(w);
            foreach (var target in Enum.GetValues<ShaderTarget>())
            {
                var result = q.Emit(target);
                if (lane == 0) Assert.Equal(207, result.Error!.Opcode);
                else Assert.True(result.IsSuccess, result.Error?.Message);
            }
        }
    }

    [Fact]
    public void ConstantCompositeCannotInventMissingLanes()
    {
        var w = Begin(5);
        w.Op(22, 1, 32);
        w.Op(23, 2, 1, 4);
        w.Op(43, 1, 3, 0x3f000000);
        w.Op(44, 2, 4, 3);
        Function(w);
        w.Op(253);
        w.Op(56);
        Assert.Equal(44, SpirvProgram.Read(w.Bytes()).Error!.Opcode);
    }

    [Fact]
    public void LiteralCompositeIndexDoesNotSelectAnotherKernelsSpecialization()
    {
        var w = new SampleWords(40);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(5, 30, "first");
        w.Entry(5, 32, "second");
        w.Op(331, 30, 38, 7, 3, 3);
        w.Op(331, 32, 38, 1, 3, 3);
        w.Op(71, 1, 1, 70);
        w.Op(21, 2, 32, 0);
        w.Op(50, 2, 1, 8);
        w.Op(43, 2, 3, 1);
        w.Op(43, 2, 4, 4);
        w.Op(23, 5, 2, 2);
        w.Op(51, 5, 6, 3, 4);
        w.Op(52, 2, 7, 81, 6, 1);
        Function(w);
        w.Op(253);
        w.Op(56);
        w.Op(54, 28, 32, 0, 29);
        w.Op(248, 33);
        w.Op(253);
        w.Op(56);
        var program = SpirvProgram.Read(w.Bytes()).Value;
        var first = program.Select("first", null).Value;
        Assert.False(first.Constants.ContainsKey(1));
        Assert.Equal(4u, first.Interface.WorkgroupSize[0]);
        Assert.Equal(8u, program.Select("second", null).Value.Interface.WorkgroupSize[0]);
    }

    [Fact]
    public void InspectionTraceSeparatesSelectionCostsWithoutTracingOtherActivities()
    {
        using var trace = new Activity(ShaderTiming.TraceName).Start();
        var q = SpirvProgram.Read(ShaderSamples.Colors()).Value.Select("main", null).Value;
        Assert.True(q.Emit(ShaderTarget.Glsl).IsSuccess);
        Assert.Equal(new[] { "read.begin", "read.end", "reflection.begin", "specialization.begin",
            "specialization.end", "reflection.end", "emission.begin", "emission.end" }, trace.Events.Select(e => e.Name));
        using var unrelated = new Activity("unrelated").Start();
        Assert.True(q.Emit(ShaderTarget.Hlsl).IsSuccess);
        Assert.Empty(unrelated.Events);
    }
}
