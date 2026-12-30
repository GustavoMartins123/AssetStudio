using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal static class VulkanPipelineState
{
    internal static VkVertexInputBindingDescription[] BuildVertexBindingDescriptions(
        VkVertexInputAttributeDescription[] vertexAttributes,
        int vertexStride,
        PreviewVertexLayoutKind layout)
    {
        if (vertexAttributes.Length == 0)
        {
            return [];
        }
        if (layout == PreviewVertexLayoutKind.Monolithic240)
        {
            if (vertexStride <= 0)
            {
                return [];
            }
            return
            [
                new VkVertexInputBindingDescription
                {
                    Binding = 0,
                    Stride = (uint)vertexStride,
                    InputRate = VK_VERTEX_INPUT_RATE_VERTEX
                }
            ];
        }

        int[] strides = ShaderPreviewRenderer.GetVertexStreamStrides(layout, vertexStride);
        var bindings = new VkVertexInputBindingDescription[strides.Length];
        for (int i = 0; i < strides.Length; i++)
        {
            bindings[i] = new VkVertexInputBindingDescription
            {
                Binding = (uint)i,
                Stride = (uint)Math.Max(0, strides[i]),
                InputRate = VK_VERTEX_INPUT_RATE_VERTEX
            };
        }
        return bindings;
    }

    internal static VkVertexInputAttributeDescription[] BuildVertexAttributeDescriptions(
        IReadOnlyList<SpirVVertexInput> spirvInputs,
        IReadOnlyList<PreviewVertexAttribute> descAttrs,
        int vertexStride,
        PreviewVertexLayoutKind layout,
        IReadOnlyDictionary<int, int>? channels)
    {
        if (spirvInputs.Count == 0 || descAttrs.Count == 0 || (layout == PreviewVertexLayoutKind.Monolithic240 && vertexStride <= 0))
        {
            return [];
        }

        var result = new List<VkVertexInputAttributeDescription>(spirvInputs.Count);
        foreach (var input in spirvInputs)
        {
            PreviewVertexAttribute? matched = descAttrs[0].Location.HasValue
                ? MatchLocation(input.Location, descAttrs)
                : channels == null ? MatchVertexAttribute(input, descAttrs) : MatchUnityChannel(input.Location, channels, descAttrs);
            if (matched is { } attr)
            {
                int byteOffset = attr.ByteOffset;
                if (layout == PreviewVertexLayoutKind.Monolithic240 &&
                    attr.SemanticName.Equals("BLENDINDICES", StringComparison.OrdinalIgnoreCase) &&
                    attr.SemanticIndex == 0 &&
                    input.ComponentKind == VertexComponentKind.Float &&
                    byteOffset == 208 &&
                    vertexStride >= 240)
                {
                    byteOffset = 224;
                }
                result.Add(new VkVertexInputAttributeDescription
                {
                    Location = (uint)input.Location,
                    Binding = (uint)Math.Max(0, attr.InputSlot),
                    Format = MapVertexAttributeFormat(attr.ComponentCount, attr.Format, attr.Signed ? VertexComponentKind.SInt32 : input.ComponentKind),
                    Offset = (uint)Math.Max(0, byteOffset)
                });
            }
            else throw new InvalidDataException($"Missing vertex attribute at SPIR-V location {input.Location}.");
        }
        return result.ToArray();
    }

    private static PreviewVertexAttribute? MatchLocation(int location, IReadOnlyList<PreviewVertexAttribute> attrs)
    {
        foreach (var attr in attrs)
            if (attr.Location == location) return attr;
        return null;
    }

    private static PreviewVertexAttribute MatchUnityChannel(int location, IReadOnlyDictionary<int, int> channels,
        IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        if (!channels.TryGetValue(location, out int source))
            throw new InvalidDataException($"No Unity channel for SPIR-V vertex location {location}.");
        var (semantic, index) = source switch
        {
            0 => ("POSITION", 0), 1 => ("NORMAL", 0), 2 => ("TANGENT", 0), 3 => ("COLOR", 0),
            >= 4 and <= 11 => ("TEXCOORD", source - 4),
            12 => ("BLENDWEIGHT", 0), 13 => ("BLENDINDICES", 0),
            _ => throw new NotSupportedException($"Unsupported Unity vertex channel {source}.")
        };
        foreach (var attribute in attributes)
            if (attribute.SemanticIndex == index && attribute.SemanticName.Equals(semantic, StringComparison.OrdinalIgnoreCase))
                return attribute;
        throw new InvalidDataException($"Missing Unity vertex attribute {semantic}{index}.");
    }

    private static PreviewVertexAttribute? MatchVertexAttribute(SpirVVertexInput input, IReadOnlyList<PreviewVertexAttribute> attrs)
    {
        if (!string.IsNullOrEmpty(input.Name))
        {
            string normalized = NormalizeSemanticName(input.Name);
            for (int i = 0; i < attrs.Count; i++)
            {
                var a = attrs[i];
                string withIndex = $"{a.SemanticName}{a.SemanticIndex}";
                if (normalized.Equals(withIndex, StringComparison.OrdinalIgnoreCase) ||
                    (a.SemanticIndex == 0 && normalized.Equals(a.SemanticName, StringComparison.OrdinalIgnoreCase)))
                {
                    return a;
                }
            }
        }

        if (input.Location >= 0 && input.Location < attrs.Count)
        {
            return attrs[input.Location];
        }

        return null;
    }

    private static string NormalizeSemanticName(string spirvName)
    {
        if (spirvName.StartsWith("in_", StringComparison.OrdinalIgnoreCase))
            return spirvName[3..];
        if (spirvName.StartsWith("vs_", StringComparison.OrdinalIgnoreCase))
            return spirvName[3..];
        if (spirvName.StartsWith("a_", StringComparison.OrdinalIgnoreCase))
            return spirvName[2..];
        return spirvName;
    }

    private static uint MapVertexAttributeFormat(int componentCount, PreviewVertexAttributeFormat attrFormat, VertexComponentKind spirvKind)
    {
        if (attrFormat == PreviewVertexAttributeFormat.Unorm8)
        {
            return VK_FORMAT_R8G8B8A8_UNORM;
        }
        int count = Math.Clamp(componentCount, 1, 4);
        if (spirvKind != VertexComponentKind.SInt32 && (attrFormat == PreviewVertexAttributeFormat.UInt32 || spirvKind == VertexComponentKind.UInt32))
        {
            return count switch
            {
                1 => VK_FORMAT_R32_UINT,
                2 => VK_FORMAT_R32G32_UINT,
                3 => VK_FORMAT_R32G32B32_UINT,
                _ => VK_FORMAT_R32G32B32A32_UINT
            };
        }
        if (spirvKind == VertexComponentKind.SInt32)
        {
            return count switch
            {
                1 => VK_FORMAT_R32_SINT,
                2 => VK_FORMAT_R32G32_SINT,
                3 => VK_FORMAT_R32G32B32_SINT,
                _ => VK_FORMAT_R32G32B32A32_SINT
            };
        }
        return count switch
        {
            1 => VK_FORMAT_R32_SFLOAT,
            2 => VK_FORMAT_R32G32_SFLOAT,
            3 => VK_FORMAT_R32G32B32_SFLOAT,
            _ => VK_FORMAT_R32G32B32A32_SFLOAT
        };
    }

    internal static uint MapBufferUsage(PreviewBufferKind kind) => kind switch
    {
        PreviewBufferKind.Vertex => VK_BUFFER_USAGE_VERTEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_BUFFER_USAGE_INDEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.Constant => VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.StructuredShaderResource => VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static uint MapSampleCount(int sampleCount) => sampleCount switch
    {
        <= 1 => VK_SAMPLE_COUNT_1_BIT,
        2 => VK_SAMPLE_COUNT_2_BIT,
        4 => VK_SAMPLE_COUNT_4_BIT,
        8 => VK_SAMPLE_COUNT_8_BIT,
        16 => VK_SAMPLE_COUNT_16_BIT,
        _ => throw new NotSupportedException($"Unsupported MSAA sample count {sampleCount}.")
    };

    internal static uint MapTopology(PreviewPrimitiveTopology topology) => topology switch
    {
        PreviewPrimitiveTopology.TriangleList => VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST,
        PreviewPrimitiveTopology.TrianglePatchList => VK_PRIMITIVE_TOPOLOGY_PATCH_LIST,
        PreviewPrimitiveTopology.PointList => VK_PRIMITIVE_TOPOLOGY_POINT_LIST,
        _ => throw new ArgumentOutOfRangeException(nameof(topology))
    };

    internal static uint MapTopologyClass(uint vkTopology) => vkTopology switch
    {
        VK_PRIMITIVE_TOPOLOGY_POINT_LIST => 0u,
        VK_PRIMITIVE_TOPOLOGY_LINE_LIST or VK_PRIMITIVE_TOPOLOGY_LINE_STRIP => 1u,
        VK_PRIMITIVE_TOPOLOGY_PATCH_LIST => 3u,
        _ => 2u
    };

    internal static uint MapCullMode(ShaderPreviewCull cull) => cull switch
    {
        ShaderPreviewCull.Off => VK_CULL_MODE_NONE,
        ShaderPreviewCull.Front => VK_CULL_MODE_FRONT_BIT,
        _ => VK_CULL_MODE_BACK_BIT
    };

    internal static uint MapCompareOp(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Never => VK_COMPARE_OP_NEVER,
        ShaderPreviewDepth.Less => VK_COMPARE_OP_LESS,
        ShaderPreviewDepth.Equal => VK_COMPARE_OP_EQUAL,
        ShaderPreviewDepth.LEqual => VK_COMPARE_OP_LESS_OR_EQUAL,
        ShaderPreviewDepth.Greater => VK_COMPARE_OP_GREATER,
        ShaderPreviewDepth.NotEqual => VK_COMPARE_OP_NOT_EQUAL,
        ShaderPreviewDepth.GEqual => VK_COMPARE_OP_GREATER_OR_EQUAL,
        ShaderPreviewDepth.Always or ShaderPreviewDepth.Off => VK_COMPARE_OP_ALWAYS,
        _ => VK_COMPARE_OP_LESS_OR_EQUAL
    };

    internal static uint MapStencilOp(ShaderPreviewStencilOp op) => op switch
    {
        ShaderPreviewStencilOp.Keep => VK_STENCIL_OP_KEEP,
        ShaderPreviewStencilOp.Zero => VK_STENCIL_OP_ZERO,
        ShaderPreviewStencilOp.Replace => VK_STENCIL_OP_REPLACE,
        ShaderPreviewStencilOp.IncrSat => VK_STENCIL_OP_INCREMENT_AND_CLAMP,
        ShaderPreviewStencilOp.DecrSat => VK_STENCIL_OP_DECREMENT_AND_CLAMP,
        ShaderPreviewStencilOp.Invert => VK_STENCIL_OP_INVERT,
        ShaderPreviewStencilOp.IncrWrap => VK_STENCIL_OP_INCREMENT_AND_WRAP,
        ShaderPreviewStencilOp.DecrWrap => VK_STENCIL_OP_DECREMENT_AND_WRAP,
        _ => VK_STENCIL_OP_KEEP
    };

    internal static VkStencilOpState MapStencilFace(ShaderPreviewStencilFace face, byte readMask, byte writeMask, byte reference) => new()
    {
        FailOp = MapStencilOp(face.Fail),
        PassOp = MapStencilOp(face.Pass),
        DepthFailOp = MapStencilOp(face.DepthFail),
        CompareOp = MapCompareOp(face.Function),
        CompareMask = readMask,
        WriteMask = writeMask,
        Reference = reference
    };

    internal static VkPipelineColorBlendAttachmentState BuildBlendAttachment(
        bool blend,
        ShaderPreviewBlend srcColor,
        ShaderPreviewBlend dstColor,
        ShaderPreviewBlend srcAlpha,
        ShaderPreviewBlend dstAlpha,
        ShaderPreviewBlendOp colorOp,
        ShaderPreviewBlendOp alphaOp,
        byte colorMask) => new()
        {
            BlendEnable = blend ? VK_TRUE : VK_FALSE,
            SrcColorBlendFactor = MapBlendFactor(srcColor, alpha: false),
            DstColorBlendFactor = MapBlendFactor(dstColor, alpha: false),
            ColorBlendOp = MapBlendOp(colorOp),
            SrcAlphaBlendFactor = MapBlendFactor(srcAlpha, alpha: true),
            DstAlphaBlendFactor = MapBlendFactor(dstAlpha, alpha: true),
            AlphaBlendOp = MapBlendOp(alphaOp),
            ColorWriteMask = (uint)(colorMask & 0x0F)
        };

    internal static VkColorBlendEquationEXT BuildColorBlendEquation(in VkPipelineColorBlendAttachmentState att) => new()
    {
        SrcColorBlendFactor = att.SrcColorBlendFactor,
        DstColorBlendFactor = att.DstColorBlendFactor,
        ColorBlendOp = att.ColorBlendOp,
        SrcAlphaBlendFactor = att.SrcAlphaBlendFactor,
        DstAlphaBlendFactor = att.DstAlphaBlendFactor,
        AlphaBlendOp = att.AlphaBlendOp
    };

    private static uint MapBlendFactor(ShaderPreviewBlend factor, bool alpha) => factor switch
    {
        ShaderPreviewBlend.Zero => VK_BLEND_FACTOR_ZERO,
        ShaderPreviewBlend.One => VK_BLEND_FACTOR_ONE,
        ShaderPreviewBlend.SrcColor => alpha ? VK_BLEND_FACTOR_SRC_ALPHA : VK_BLEND_FACTOR_SRC_COLOR,
        ShaderPreviewBlend.OneMinusSrcColor => alpha ? VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA : VK_BLEND_FACTOR_ONE_MINUS_SRC_COLOR,
        ShaderPreviewBlend.DstColor => alpha ? VK_BLEND_FACTOR_DST_ALPHA : VK_BLEND_FACTOR_DST_COLOR,
        ShaderPreviewBlend.OneMinusDstColor => alpha ? VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA : VK_BLEND_FACTOR_ONE_MINUS_DST_COLOR,
        ShaderPreviewBlend.SrcAlpha => VK_BLEND_FACTOR_SRC_ALPHA,
        ShaderPreviewBlend.OneMinusSrcAlpha => VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA,
        ShaderPreviewBlend.DstAlpha => VK_BLEND_FACTOR_DST_ALPHA,
        ShaderPreviewBlend.OneMinusDstAlpha => VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA,
        ShaderPreviewBlend.SrcAlphaSaturate => alpha ? VK_BLEND_FACTOR_ONE : VK_BLEND_FACTOR_SRC_ALPHA_SATURATE,
        _ => throw new NotSupportedException($"Unsupported blend factor {factor}.")
    };

    private static uint MapBlendOp(ShaderPreviewBlendOp op) => op switch
    {
        ShaderPreviewBlendOp.Add => VK_BLEND_OP_ADD,
        ShaderPreviewBlendOp.Sub => VK_BLEND_OP_SUBTRACT,
        ShaderPreviewBlendOp.RevSub => VK_BLEND_OP_REVERSE_SUBTRACT,
        ShaderPreviewBlendOp.Min => VK_BLEND_OP_MIN,
        ShaderPreviewBlendOp.Max => VK_BLEND_OP_MAX,
        _ => VK_BLEND_OP_ADD
    };
}
