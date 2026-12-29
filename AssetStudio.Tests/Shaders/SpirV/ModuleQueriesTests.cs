using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class ModuleQueriesTests
{
    [Fact]
    public void SpecializedWorkgroupConstantOverridesLiteralModeAcrossEntries()
    {
        var module = SpirvProgram.Read(ShaderSamples.WorkgroupConstant()).Value;
        var first = module.Select("left", SpirvStage.Compute).Value;
        var invalid = module.Select("right", SpirvStage.Compute, new Dictionary<uint, ulong> { [0] = 0 });
        Assert.False(invalid.IsSuccess);
        var second = module.Select("right", SpirvStage.Compute, new Dictionary<uint, ulong> { [0] = 8 }).Value;
        Assert.Equal(new uint[] { 4, 1, 1 }, first.Interface.WorkgroupSize);
        Assert.Equal(new uint[] { 8, 1, 1 }, second.Interface.WorkgroupSize);
        Assert.Contains("local_size_x = 8", second.Emit(ShaderTarget.Glsl).Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TruncationAndHostileWordsNeverPoisonTheNextRead()
    {
        var input = ShaderSamples.Kernel();
        for (int end = 0; end < input.Length; end += sizeof(uint))
            Assert.False(SpirvProgram.Read(input.AsSpan(0, end)).IsSuccess);
        Assert.False(SpirvProgram.Read(input.AsSpan(1)).IsSuccess);
        foreach (var (word, bad) in new (int, uint)[] { (0, 0), (1, 0x10700), (3, uint.MaxValue), (4, 1),
            (5, 17), (12, uint.MaxValue), (13, uint.MaxValue), (15, uint.MaxValue) })
        {
            byte[] bytes = (byte[])input.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(word * 4), bad);
            if (word == 13)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(14 * 4), uint.MaxValue);
            var read = SpirvProgram.Read(bytes);
            Assert.False(read.IsSuccess, $"Word {word} was accepted.");
            Assert.NotNull(read.Error);
        }
        var copy = (byte[])input.Clone();
        for (int pos = 0; pos < copy.Length; pos += 4) Array.Reverse(copy, pos, 4);
        var program = SpirvProgram.Read(copy).Value;
        Assert.Equal(SpirvStage.Compute, Assert.Single(program.Entries).Stage);
        Assert.Equal("main", program.Entries[0].Name);
        Assert.Equal(ShaderStatus.Cancelled, SpirvProgram.Read(input, new(true)).Error!.Status);
        Assert.Equal(ShaderStatus.Cancelled, program.Select(null, null, cancellation: new(true)).Error!.Status);
        var query = program.Select("main", SpirvStage.Compute).Value;
        Assert.Equal(ShaderStatus.Cancelled, query.Emit(ShaderTarget.Msl, new(true)).Error!.Status);
        Assert.True(query.Emit(ShaderTarget.Glsl).IsSuccess);
        Assert.True(SpirvProgram.Read(input).IsSuccess);
    }

    [Fact]
    public void UnknownInstructionMayBeInspectedButNeverExecuted()
    {
        var module = ShaderSamples.Colors();
        int store = module.Length - 8 * 4;
        BinaryPrimitives.WriteUInt16LittleEndian(module.AsSpan(store), ushort.MaxValue);
        var program = SpirvProgram.Read(module).Value;
        Assert.True(program.IsPartial);
        var query = program.Select(null, null).Value;
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            var issue = query.Emit(target).Error!;
            Assert.Equal(ShaderStatus.Unsupported, issue.Status);
            Assert.Equal(store / 4, issue.Word);
            Assert.Equal(65535, issue.Opcode);
            Assert.Equal(target, issue.Target);
        }
    }

    [Fact]
    public async Task EntryLocalSizeArrayAndAccessAreIsolated()
    {
        var bytes = ShaderSamples.Specialized();
        var copy = (byte[])bytes.Clone();
        var module = SpirvProgram.Read(bytes).Value;
        var ambiguous = module.Select(null, SpirvStage.Compute).Error!;
        Assert.Equal(ShaderStatus.Ambiguous, ambiguous.Status);
        Assert.Equal(2, ambiguous.Candidates!.Count);
        var rejected = module.Select("first", null, new Dictionary<uint, ulong> { [0] = 0 });
        Assert.Equal(ShaderStatus.Invalid, rejected.Error!.Status);
        var work = new uint[] { 4, 8, 4, 8 }.Select(n => Task.Run(() =>
            module.Select("first", null, new Dictionary<uint, ulong> { [0] = n }).Value));
        var selections = await Task.WhenAll(work);
        Assert.Equal(new uint[] { 4, 8, 4, 8 }, selections.Select(s => s.Interface.WorkgroupSize[0]));
        Assert.Equal(new ulong?[] { 16, 32, 16, 32 }, selections.Select(s =>
            s.Interface.Resources.Single(r => r.Usage == ShaderUsage.Used).Layout!.End));
        var other = module.Select("second", null).Value;
        Assert.Equal(2u, other.Interface.WorkgroupSize[0]);
        Assert.Equal(1u, other.Interface.Resources.Single(r => r.Usage == ShaderUsage.Used).Set);
        Assert.Equal(0u, selections[0].Interface.Resources.Single(r => r.Usage == ShaderUsage.Used).Set);
        Assert.Equal(copy, bytes);
    }

    [Fact]
    public async Task AllTargetOrdersAreDeterministicWithoutAGraphicsDevice()
    {
        foreach (var bytes in new[] { ShaderSamples.Position(), ShaderSamples.Colors(), ShaderSamples.Kernel() })
        {
            var original = (byte[])bytes.Clone();
            var module = SpirvProgram.Read(bytes).Value;
            var query = module.Select(null, null).Value;
            var targets = Enum.GetValues<ShaderTarget>();
            var first = targets.ToDictionary(t => t, t => query.Emit(t).Value.Text);
            var orders = from a in targets from b in targets where b != a
                         from c in targets where c != a && c != b
                         from d in targets where d != a && d != b && d != c
                         select new[] { a, b, c, d };
            await Task.WhenAll(orders.Select(order => Task.Run(() =>
            {
                foreach (var t in order) Assert.Equal(first[t], query.Emit(t).Value.Text);
            })));
            Assert.Equal(original, bytes);
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void SmolvAndRawSpirvShareOnlyTheUnityEnvelope(int slots)
    {
        // Hand-encoded compute entry, local size 1 x 1 x 1, empty body.
        byte[] compressed = [76, 79, 77, 83, 0, 3, 1, 0, 0, 0, 0, 0, 5, 0, 0, 0, 0, 0, 0, 0, 140, 0, 0, 0,
            145, 2, 1, 160, 4, 0, 1, 207, 14, 5, 3, 237, 194, 165, 243, 6, 0, 208, 2, 3, 17, 1, 1, 1, 147, 2, 2, 161, 4, 2, 1, 198, 6, 1, 2, 0, 2, 24, 2, 141, 30, 136, 6];
        var raw = ShaderSamples.Colors();
        int start = 4 + slots * 8, next = start + compressed.Length + 5;
        var bytes = new byte[next + raw.Length];
        void Put(int pos, int n) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(pos), n);
        Put(4, start);
        Put(8, compressed.Length);
        Put(4 + (slots - 1) * 8, next);
        Put(8 + (slots - 1) * 8, raw.Length);
        compressed.CopyTo(bytes, start);
        raw.CopyTo(bytes, next);
        var result = UnityShaderPayload.Extract(bytes);
        Assert.Equal(2, result.Count);
        Assert.Null(result[0].Error);
        Assert.Equal("main", result[0].Module!.Entries.Single().Name);
        var kernel = result[0].Module!.Select("main", SpirvStage.Compute).Value;
        Assert.Equal(new uint[] { 1, 1, 1 }, kernel.Interface.WorkgroupSize);
        Assert.Equal(raw, result[1].Bytes);
        Put(start + 20, int.MaxValue - 3);
        var broken = UnityShaderPayload.Extract(bytes);
        Assert.NotNull(broken[0].Error);
        Assert.Null(broken[1].Error);
        Put(4 + (slots - 1) * 8, start + 4);
        Assert.All(UnityShaderPayload.Extract(bytes), s => Assert.Contains("Overlapping", s.Error!.Message));
        Assert.False(UnityShaderPayload.TryUnpack(compressed.AsSpan(0, compressed.Length - 1), out _));
    }

    [Fact]
    public void RuntimeTailRemainsIndeterminateAndHasARealRegisterPlan()
    {
        var q = SpirvProgram.Read(ShaderSamples.Kernel()).Value.Select(null, null).Value;
        var buffer = Assert.Single(q.Interface.Resources);
        Assert.Equal(ShaderAccess.ReadWrite, buffer.Access);
        Assert.Null(buffer.Layout!.End);
        Assert.Null(buffer.Layout.AlignedSize);
        Assert.Equal(0ul, buffer.Layout.MinimumSize);
        Assert.Equal(4ul, Assert.Single(buffer.Layout.Fields).ArrayStride);
        Assert.Equal("u", Assert.Single(q.Bindings(ShaderTarget.Hlsl)).Register);
        Assert.Equal("storage", Assert.Single(q.Bindings(ShaderTarget.Glsl)).Register);
    }
}
