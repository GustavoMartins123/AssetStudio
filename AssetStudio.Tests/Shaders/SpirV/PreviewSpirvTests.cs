using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class PreviewSpirvTests
{
    internal static ShaderPreviewStage VertexInputs(params int[] channels)
    {
        var words = new List<uint> { 0x07230203, 0x00010000, 0, (uint)(15 + 2 * channels.Length), 0 };
        void Instruction(uint op, params uint[] operands)
        {
            words.Add(((uint)(operands.Length + 1) << 16) | op);
            words.AddRange(operands);
        }
        var ids = Enumerable.Range(0, channels.Length).Select(i => (uint)(15 + i)).ToArray();
        Instruction(17, 1);
        Instruction(14, 0, 1);
        Instruction(15, [0, 12, 0x6e69616d, 0, 11, .. ids]);
        Instruction(71, 11, 11, 0);
        var map = new Dictionary<int, int>();
        for (int i = 0; i < ids.Length; i++)
        {
            int location = 2 * i + 1;
            map[location] = channels[i];
            Instruction(71, ids[i], 30, (uint)location);
        }
        Instruction(19, 1);
        Instruction(33, 2, 1);
        Instruction(22, 3, 32);
        Instruction(23, 4, 3, 3);
        Instruction(32, 5, 1, 4);
        Instruction(21, 6, 32, 0);
        Instruction(23, 7, 6, 4);
        Instruction(32, 8, 1, 7);
        Instruction(23, 9, 3, 4);
        Instruction(32, 10, 3, 9);
        Instruction(59, 10, 11, 3);
        Instruction(46, 9, 14);
        for (int i = 0; i < ids.Length; i++)
            Instruction(59, channels[i] == 13 ? 8u : 5u, ids[i], 1);
        Instruction(54, 1, 12, 0, 2);
        Instruction(248, 13);
        for (int i = 0; i < ids.Length; i++)
            Instruction(61, channels[i] == 13 ? 7u : 4u, ids[i] + (uint)ids.Length, ids[i]);
        Instruction(62, 11, 14);
        Instruction(253);
        Instruction(56);
        byte[] bytes = new byte[words.Count * sizeof(uint)];
        for (int i = 0; i < words.Count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), words[i]);
        return new ShaderPreviewStage(bytes, [], []) { VertexChannels = map };
    }

    [Fact]
    public void TwoFloatTriplesRequireTheChannelMapToIdentifyNormals()
    {
        var withNormal = VertexInputs(0, 1);
        Assert.True(ShaderPreviewRenderer.UsesVertexNormal(withNormal));
        Assert.False(ShaderPreviewRenderer.UsesVertexNormal(VertexInputs(0, 4)));
        var stripped = withNormal with { VertexChannels = null };
        Assert.Null(ShaderPreviewRenderer.UsesVertexNormal(stripped));
        Assert.Throws<InvalidDataException>(() => ShaderPreviewRenderer.ExtractVertexAttributes(stripped, true, false));
        var signature = PreviewSpirv.Resolve(stripped, ShaderPreviewProgramKind.Vertex).Interface;
        var named = signature with
        {
            Inputs = [signature.Inputs[0] with { Name = "in_POSITION0" }, signature.Inputs[1] with { Name = "in_NORMAL0" }]
        };
        Assert.True(PreviewSpirv.UsesNormal(named, null));
        Assert.False(PreviewSpirv.UsesNormal(named, new Dictionary<int, int> { [1] = 0, [3] = 4 }));
        Assert.False(PreviewSpirv.UsesNormal(named with
        {
            Inputs = [named.Inputs[0], named.Inputs[1] with { Usage = ShaderUsage.Declared }]
        }, null));
    }

    [Fact]
    public void CombinedDescriptorUsesTheTextureSamplerWithoutChangingTheUnityBinding()
    {
        var original = new ShaderPreviewStage(PreviewSpirvTransformTests.Tint(), [],
            [new("palette", 0, -1, ShaderPreviewTextureDimension.Texture2D)]) { EntryPoint = "tint" };
        var prepared = PreviewSpirv.PrepareSamplers(original, ShaderPreviewProgramKind.Pixel);
        var signature = PreviewSpirv.Resolve(original, ShaderPreviewProgramKind.Pixel).Interface;
        Assert.Same(original.Bytecode, prepared.Bytecode);
        Assert.Equal(-1, original.Textures.Single().SamplerSlot);
        Assert.Equal(0, prepared.Textures.Single().SamplerSlot);
        PreviewSpirv.ValidateBindings(prepared, signature);
        var unrelated = original with { Textures = [original.Textures[0] with { Slot = 1 }] };
        Assert.Same(unrelated, PreviewSpirv.PrepareSamplers(unrelated, ShaderPreviewProgramKind.Pixel));
        Assert.Throws<NotSupportedException>(() => PreviewSpirv.ValidateBindings(unrelated, signature));
        var remapped = prepared with { Textures = [prepared.Textures[0] with { SamplerSlot = 1 }] };
        var renamed = prepared with { Textures = [prepared.Textures[0] with { Name = "new material" }] };
        var key = D3D11ShaderPreviewRenderer.SceneRenderer.ComputeStageMetadataDigest(prepared);
        Assert.NotEqual(key, D3D11ShaderPreviewRenderer.SceneRenderer.ComputeStageMetadataDigest(remapped));
        Assert.Equal(key, D3D11ShaderPreviewRenderer.SceneRenderer.ComputeStageMetadataDigest(renamed));
    }

    [Fact]
    public void StructuredUploadsMatchTheReflectedStrideAndPackedDescriptorAddress()
    {
        var stage = new ShaderPreviewStage(ShaderSamples.Kernel(), [], []);
        var info = PreviewSpirv.Resolve(stage, ShaderPreviewProgramKind.Compute).Interface;
        var buffer = Assert.Single(info.Resources);
        Assert.Empty(SceneStructuredBufferReflection.ExtractStructuredBufferStrides(info));
        var input = buffer with { Set = 3, Binding = 7, Access = ShaderAccess.Read };
        var slot = Assert.Single(SceneStructuredBufferReflection.ExtractStructuredBufferStrides(info with { Resources = [input] }));
        Assert.Equal(0x30007, slot.Slot);
        Assert.Equal(4, slot.Stride);
        SceneStructuredBufferReflection.ValidateUpload(stage, slot.Stride, new(4, new byte[12]));
        Assert.Throws<InvalidDataException>(() => SceneStructuredBufferReflection.ValidateUpload(stage, slot.Stride, new(8, new byte[16])));
        Assert.Throws<InvalidDataException>(() => SceneStructuredBufferReflection.ValidateUpload(stage, slot.Stride, new(4, new byte[11])));
    }

    [Fact]
    public void ProceduralVertexIndexDoesNotRequireAMeshAttribute()
    {
        var b = new SampleWords(15);
        b.Op(17, 1);
        b.Op(14, 0, 1);
        b.Entry(0, 10, "main", 7, 8);
        b.Op(71, 7, 11, 42);
        b.Op(71, 8, 11, 0);
        b.Op(19, 1);
        b.Op(33, 2, 1);
        b.Op(21, 3, 32, 0);
        b.Op(22, 4, 32);
        b.Op(23, 5, 4, 4);
        b.Op(32, 6, 1, 3);
        b.Op(59, 6, 7, 1);
        b.Op(32, 9, 3, 5);
        b.Op(59, 9, 8, 3);
        b.Op(54, 1, 10, 0, 2);
        b.Op(248, 11);
        b.Op(61, 3, 12, 7);
        b.Op(112, 4, 13, 12);
        b.Op(80, 5, 14, 13, 13, 13, 13);
        b.Op(62, 8, 14);
        b.Op(253);
        b.Op(56);
        var stage = new ShaderPreviewStage(b.Bytes(), [], []);
        var input = PreviewSpirv.Resolve(stage, ShaderPreviewProgramKind.Vertex).Interface.Inputs.Single();
        Assert.Equal(ShaderUsage.Used, input.Usage);
        Assert.Equal(42u, input.BuiltIn);
        Assert.False(ShaderPreviewRenderer.UsesVertexNormal(stage));
        Assert.Empty(ShaderPreviewRenderer.ExtractVertexAttributes(stage, false, false));
    }

    [Fact]
    public void SparseInputsRetainLocationAndUseTheActualPackedStream()
    {
        var stage = VertexInputs(0, 3, 5, 13);
        var inputs = ShaderPreviewRenderer.ExtractVertexAttributes(stage, true, false);
        Assert.Equal(new int?[] { 1, 3, 5, 7 }, inputs.Select(x => x.Location));
        Assert.DoesNotContain(inputs, x => x.SemanticName == "TANGENT");
        Assert.Equal(80, inputs[2].ByteOffset);
        Assert.Equal(PreviewVertexAttributeFormat.UInt32, inputs[3].Format);
        Assert.Equal(208, inputs[3].ByteOffset);
        var compact = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(inputs[..3], PreviewVertexLayoutKind.SplitCompact64);
        Assert.Equal(PreviewVertexAttributeFormat.Unorm8, compact[1].Format);
        Assert.Equal(1, compact[1].InputSlot);
        Assert.Equal(28, compact[1].ByteOffset);
        Assert.Equal(3, compact[1].Location);
        Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewRenderer.ResolveVertexAttributesForLayout(inputs, PreviewVertexLayoutKind.SplitCompact64));
        Assert.Empty(ShaderPreviewRenderer.ExtractVertexAttributes(VertexInputs(), false, false));
    }

    [Fact]
    public void ColorCountDoesNotCollapseSparseLocationsOrIncludeSystemOutputs()
    {
        var pixel = new ShaderPreviewStage(ShaderSamples.Colors(), [], []);
        var info = PreviewSpirv.Resolve(pixel, ShaderPreviewProgramKind.Pixel).Interface;
        var attachments = PreviewSpirv.Attachments(info);
        Assert.Equal(2, attachments.Count);
        Assert.Equal(new[] { 0, 2 }, attachments.Locations);
        Assert.Equal(3, ShaderPreviewRenderer.CountPixelColorTargets(pixel));
        Assert.Throws<NotSupportedException>(() => attachments.Validate(2));
        var depth = info.Outputs[0] with { Location = null, BuiltIn = 22, Components = 1 };
        var coverage = depth with { BuiltIn = 20 };
        var system = PreviewSpirv.Attachments(info with { Outputs = [depth, coverage] });
        Assert.Equal(0, system.Count);
        Assert.Equal(0, system.Extent);
        Assert.True(system.Depth);
        Assert.True(system.Coverage);
        var dual = PreviewSpirv.Attachments(info with { Outputs = [info.Outputs[0], info.Outputs[0] with { Index = 1 }] });
        Assert.Equal(1, dual.Count);
        Assert.Throws<NotSupportedException>(() => dual.Validate(2));
    }

    [Fact]
    public void DepthOnlyAndDiscardPassesRetainTheirFragmentStage()
    {
        var b = new SampleWords(9);
        b.Op(17, 1);
        b.Op(14, 0, 1);
        b.Entry(4, 7, "depth", 5);
        b.Op(16, 7, 7);
        b.Op(16, 7, 12);
        b.Op(71, 5, 11, 22);
        b.Op(19, 1);
        b.Op(33, 2, 1);
        b.Op(22, 3, 32);
        b.Op(32, 4, 3, 3);
        b.Op(59, 4, 5, 3);
        b.Op(43, 3, 6, 0x3f000000);
        b.Op(54, 1, 7, 0, 2);
        b.Op(248, 8);
        b.Op(62, 5, 6);
        b.Op(253);
        b.Op(56);
        var depth = new ShaderPreviewStage(b.Bytes(), [], []) { EntryPoint = "depth" };
        Assert.Equal(0, ShaderPreviewRenderer.CountPixelColorTargets(depth));
        Assert.True(ShaderPreviewRenderer.NeedsFragmentInDepthPass(depth));
        Assert.False(ShaderPreviewRenderer.NeedsFragmentInDepthPass(new ShaderPreviewStage(ShaderSamples.Colors(), [], [])));

        var discard = new SampleWords(5);
        discard.Op(17, 1);
        discard.Op(14, 0, 1);
        discard.Entry(4, 3, "main");
        discard.Op(16, 3, 7);
        discard.Op(19, 1);
        discard.Op(33, 2, 1);
        discard.Op(54, 1, 3, 0, 2);
        discard.Op(248, 4);
        discard.Op(252);
        discard.Op(56);
        Assert.True(ShaderPreviewRenderer.NeedsFragmentInDepthPass(new ShaderPreviewStage(discard.Bytes(), [], [])));
    }

    [Fact]
    public void StageIdentityAndInterfaceAreCheckedBeforeDeviceCreation()
    {
        var vertex = VertexInputs(0);
        Assert.Throws<InvalidDataException>(() => PreviewSpirv.Resolve(vertex, ShaderPreviewProgramKind.Pixel));
        Assert.Throws<InvalidDataException>(() => PreviewSpirv.Resolve(vertex with { EntryPoint = "missing" }, ShaderPreviewProgramKind.Vertex));
        var selected = PreviewSpirv.Resolve(vertex, ShaderPreviewProgramKind.Vertex);
        Assert.Same(selected, PreviewSpirv.Resolve(vertex, ShaderPreviewProgramKind.Vertex));
        var ps = PreviewSpirv.Resolve(new ShaderPreviewStage(ShaderSamples.Colors(), [], []), ShaderPreviewProgramKind.Pixel).Interface;
        PreviewSpirv.Link(selected.Interface, ps);
        Assert.Throws<InvalidDataException>(() => PreviewSpirv.Link(selected.Interface, ps with { Inputs = selected.Interface.Inputs }));
    }
}
