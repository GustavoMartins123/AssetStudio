using System;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private sealed class CachedBytecodeDigest(ShaderContentDigest digest)
    {
        internal readonly ShaderContentDigest Digest = digest;
    }

    internal readonly record struct StageDigestSet(
        ShaderContentDigest Vertex,
        ShaderContentDigest Fragment,
        ShaderContentDigest Hull,
        ShaderContentDigest Domain,
        ShaderContentDigest Geometry);

    private static readonly ConditionalWeakTable<byte[], CachedBytecodeDigest> s_stageDigestCache = new();

    internal static ShaderContentDigest GetStageDigest(byte[]? code) => GetStageDigest(code, out _);

    internal static ShaderContentDigest GetStageDigest(byte[]? code, out bool wasCached)
    {
        if (code == null)
        {
            wasCached = true;
            return default;
        }
        if (s_stageDigestCache.TryGetValue(code, out var existing))
        {
            wasCached = true;
            return existing.Digest;
        }
        wasCached = false;
        var computed = s_stageDigestCache.GetValue(code, static bytes => new CachedBytecodeDigest(ShaderContentDigest.Compute(bytes)));
        return computed.Digest;
    }

    internal static StageDigestSet ComputeStageDigests(PreviewGraphicsPipelineDesc desc) => new(
        Vertex: GetStageDigest(desc.NativeVertex?.Bytecode ?? desc.Vertex.Bytecode),
        Fragment: GetStageDigest(desc.NativeFragment?.Bytecode ?? desc.Fragment?.Bytecode),
        Hull: GetStageDigest(desc.NativeHull?.Bytecode ?? desc.Hull?.Bytecode),
        Domain: GetStageDigest(desc.NativeDomain?.Bytecode ?? desc.Domain?.Bytecode),
        Geometry: GetStageDigest(desc.NativeGeometry?.Bytecode ?? desc.Geometry?.Bytecode));

    internal static AttachmentKey MakeAttachmentKey(
        PreviewTextureFormat? colorFormat,
        PreviewTextureFormat? depthFormat = null,
        int sampleCount = 1,
        PreviewPrimitiveTopology topology = PreviewPrimitiveTopology.TriangleList,
        bool includeStencil = false,
        bool srgb = false)
    {
        ulong colors = 0;
        int count = 0;
        if (colorFormat is { } cf)
        {
            colors = (ulong)checked((byte)DxFormat(cf, srgb));
            count = 1;
        }
        return MakeAttachmentKeyCore(colors, count, depthFormat, sampleCount, topology, includeStencil);
    }

    internal static AttachmentKey MakeAttachmentKey(
        System.Collections.Generic.IReadOnlyList<PreviewTextureFormat>? colorFormats,
        PreviewTextureFormat? depthFormat = null,
        int sampleCount = 1,
        PreviewPrimitiveTopology topology = PreviewPrimitiveTopology.TriangleList,
        bool includeStencil = false,
        bool srgb = false)
    {
        ulong colors = 0;
        int count = 0;
        if (colorFormats is { Count: > 0 })
        {
            int limit = Math.Min(colorFormats.Count, 8);
            count = limit;
            for (int i = 0; i < limit; i++)
                colors |= (ulong)checked((byte)DxFormat(colorFormats[i], srgb)) << (8 * i);
        }
        return MakeAttachmentKeyCore(colors, count, depthFormat, sampleCount, topology, includeStencil);
    }

    private static AttachmentKey MakeAttachmentKeyCore(
        ulong colors,
        int count,
        PreviewTextureFormat? depthFormat,
        int sampleCount,
        PreviewPrimitiveTopology topology,
        bool includeStencil)
    {
        int depth = 0;
        if (depthFormat is { } df)
        {
            depth = df == PreviewTextureFormat.Depth32Float && includeStencil ? 20 : DxFormat(df);
        }
        int nativeTopology = topology switch
        {
            PreviewPrimitiveTopology.TriangleList => 3,
            PreviewPrimitiveTopology.TrianglePatchList => 4,
            PreviewPrimitiveTopology.PointList => 1,
            _ => throw new NotSupportedException($"Unsupported topology {topology}.")
        };
        return new AttachmentKey(colors, count, depth, Math.Max(1, sampleCount), nativeTopology);
    }

    private static int AttributeFormat(PreviewVertexAttribute attribute)
    {
        if (attribute.Format == PreviewVertexAttributeFormat.Unorm8)
            return attribute.ComponentCount switch
            {
                1 => 61, 2 => 49, 4 => 28,
                _ => throw new NotSupportedException("An R8G8B8 vertex format is unavailable in DXGI.")
            };
        int offset = attribute.Format switch
        {
            PreviewVertexAttributeFormat.Float => 0,
            PreviewVertexAttributeFormat.UInt32 => attribute.Signed ? 2 : 1,
            _ => throw new NotSupportedException($"Unsupported vertex format {attribute.Format}.")
        };
        return offset + (attribute.ComponentCount switch
        {
            1 => 41, 2 => 16, 3 => 6, 4 => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(attribute))
        });
    }

    private static int BlendFactor(ShaderPreviewBlend factor, bool alpha = false) => factor switch
    {
        ShaderPreviewBlend.Zero => 1,
        ShaderPreviewBlend.One => 2,
        ShaderPreviewBlend.SrcColor => alpha ? 5 : 3,
        ShaderPreviewBlend.OneMinusSrcColor => alpha ? 6 : 4,
        ShaderPreviewBlend.SrcAlpha => 5,
        ShaderPreviewBlend.OneMinusSrcAlpha => 6,
        ShaderPreviewBlend.DstAlpha => 7,
        ShaderPreviewBlend.OneMinusDstAlpha => 8,
        ShaderPreviewBlend.DstColor => alpha ? 7 : 9,
        ShaderPreviewBlend.OneMinusDstColor => alpha ? 8 : 10,
        ShaderPreviewBlend.SrcAlphaSaturate => alpha ? 2 : 11,
        _ => throw new ArgumentOutOfRangeException(nameof(factor))
    };

    private static StencilFace StencilState(ShaderPreviewStencilFace? face) => face == null
        ? new() { Fail = 1, DepthFail = 1, Pass = 1, Function = 8 }
        : new()
        {
            Fail = (int)face.Fail, DepthFail = (int)face.DepthFail, Pass = (int)face.Pass,
            Function = face.Function == ShaderPreviewDepth.Off ? 8 : (int)face.Function
        };

    private static GraphicsStateDesc GraphicsState(PreviewGraphicsPipelineDesc desc, AttachmentKey targets)
    {
        var s = desc.State;
        var stencil = targets.Depth is 45 or 20 ? s.Stencil : null;
        var blends = desc.ColorTargetBlends ?? s.ColorTargetBlends;
        var global = new PreviewRenderTargetBlendDesc(s.Blend, s.Source, s.Destination,
            s.SourceAlpha, s.DestinationAlpha, s.Operation, s.AlphaOperation, s.ColorMask);
        bool depth = targets.Depth != 0 && s.ZTest != ShaderPreviewDepth.Off;
        var state = new GraphicsStateDesc
        {
            AlphaToCoverage = s.AlphaToMask && targets.Samples > 1 ? 1 : 0,
            IndependentBlend = targets.Count > 1 ? 1 : 0,
            SampleMask = uint.MaxValue,
            Topology = targets.Topology,
            ColorCount = targets.Count,
            DepthFormat = targets.Depth,
            Samples = targets.Samples,
            Raster = new()
            {
                Fill = 3, Cull = (int)s.Cull,
                FrontCounterClockwise = desc.FrontCounterClockwise ? 1 : 0,
                Bias = s.OffsetUnits, SlopeScale = s.OffsetFactor,
                DepthClip = s.ZClip ? 1 : 0, Multisample = targets.Samples > 1 ? 1 : 0,
                Conservative = s.Conservative ? 1 : 0
            },
            Depth = new()
            {
                Enable = depth ? 1 : 0, Write = depth && s.ZWrite ? 1 : 0,
                Function = depth ? (int)s.ZTest : 8,
                StencilEnable = stencil == null ? 0 : 1,
                ReadMask = stencil?.ReadMask ?? 0, WriteMask = stencil?.WriteMask ?? 0,
                Front = StencilState(stencil?.Front), Back = StencilState(stencil?.Back)
            }
        };
        for (int i = 0; i < 8; i++)
        {
            int format = targets.Format(i);
            state.Formats[i] = format;
            var value = blends != null && i < blends.Count ? blends[i] : global;
            bool enabled = format != 0 && value.Blend && value.ColorMask != 0;
            state.Blends[i] = new()
            {
                Enabled = enabled ? 1 : 0,
                Source = enabled ? BlendFactor(value.Source) : 2,
                Destination = enabled ? BlendFactor(value.Destination) : 1,
                Operation = enabled ? (int)value.Operation + 1 : 1,
                SourceAlpha = enabled ? BlendFactor(value.SourceAlpha, true) : 2,
                DestinationAlpha = enabled ? BlendFactor(value.DestinationAlpha, true) : 1,
                AlphaOperation = enabled ? (int)value.AlphaOperation + 1 : 1,
                Mask = format == 0 ? (byte)0 : value.ColorMask
            };
        }
        return state;
    }

    internal static ShaderContentDigest GraphicsKey(PreviewGraphicsPipelineDesc desc, ShaderContentDigest signature,
        AttachmentKey targets)
    {
        var stages = ComputeStageDigests(desc);
        return GraphicsKey(desc, signature, targets, in stages);
    }

    internal static ShaderContentDigest GraphicsKey(PreviewGraphicsPipelineDesc desc, ShaderContentDigest signature,
        AttachmentKey targets, in StageDigestSet stages)
    {
        using var key = ShaderDigestBuilder.Create();
        key.AppendDigest(signature);
        key.AppendDigest(stages.Vertex);
        key.AppendDigest(stages.Fragment);
        key.AppendDigest(stages.Hull);
        key.AppendDigest(stages.Domain);
        key.AppendDigest(stages.Geometry);
        key.AppendInt32(desc.VertexAttributes.Count);
        foreach (var input in desc.VertexAttributes)
        {
            key.AppendUtf8(input.SemanticName);
            key.AppendInt32(input.SemanticIndex);
            key.AppendInt32(input.InputSlot);
            key.AppendInt32(input.ByteOffset);
            key.AppendInt32(AttributeFormat(input));
            key.AppendInt32(input.InstanceStepRate);
        }
        var state = GraphicsState(desc, targets);
        key.AppendInt32(targets.Topology);
        key.AppendInt32(targets.Samples);
        key.AppendInt32(targets.Depth);
        key.AppendUInt64(targets.Colors);
        key.AppendInt32(targets.Count);
        key.AppendInt32(state.AlphaToCoverage);
        key.AppendInt32(state.Raster.Cull);
        key.AppendInt32(state.Raster.FrontCounterClockwise);
        key.AppendInt32(state.Raster.Bias);
        key.AppendInt32(BitConverter.SingleToInt32Bits(state.Raster.SlopeScale));
        key.AppendInt32(state.Raster.DepthClip);
        key.AppendInt32(state.Raster.Conservative);
        key.AppendInt32(state.Depth.Enable);
        key.AppendInt32(state.Depth.Write);
        key.AppendInt32(state.Depth.Function);
        key.AppendInt32(state.Depth.StencilEnable);
        key.AppendByte(state.Depth.ReadMask);
        key.AppendByte(state.Depth.WriteMask);
        AddStencil(state.Depth.Front);
        AddStencil(state.Depth.Back);
        for (int i = 0; i < targets.Count; i++)
        {
            var blend = state.Blends[i];
            key.AppendInt32(blend.Enabled);
            key.AppendInt32(blend.Source);
            key.AppendInt32(blend.Destination);
            key.AppendInt32(blend.Operation);
            key.AppendInt32(blend.SourceAlpha);
            key.AppendInt32(blend.DestinationAlpha);
            key.AppendInt32(blend.AlphaOperation);
            key.AppendByte(blend.Mask);
        }
        return key.Finish();

        void AddStencil(StencilFace face)
        {
            key.AppendInt32(face.Fail);
            key.AppendInt32(face.DepthFail);
            key.AppendInt32(face.Pass);
            key.AppendInt32(face.Function);
        }
    }
}
