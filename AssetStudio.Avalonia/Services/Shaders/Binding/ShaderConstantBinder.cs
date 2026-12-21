using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Binding;

/// <summary>
/// Zero-allocation constant buffer binder for draw and compute operations using
/// JIT-devirtualized generic <c>struct</c> resolvers over <see cref="Span{T}"/>.
/// </summary>
internal static class ShaderConstantBinder
{
    internal static byte[] BindConstants(
        ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye,
        int width, int height, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting,
        IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform,
        ShaderPreviewParameter? unusedVertexParameter)
    {
        var data = new byte[(buffer.Size + 15) & ~15];
        BindConstantsInto(data, scene, draw, buffer, view, projection, eye, width, height, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);
        return data;
    }

    internal static void BindConstantsInto(
        Span<byte> destination, ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye,
        int width, int height, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting,
        IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform,
        ShaderPreviewParameter? unusedVertexParameter)
    {
        int safeWidth = Math.Max(1, width);
        int safeHeight = Math.Max(1, height);
        var provider = scene.PipelineProvider;
        bool allowSoft = provider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;
        var resolver = new DrawConstantResolver(
            scene, draw, buffer, view, projection, eye, safeWidth, safeHeight, captures,
            time, deltaTime, lighting, cameraTextures, motion, billboardTransform, provider, allowSoft);
        PackConstantsInto(destination, buffer, in resolver, unusedVertexParameter, allowSoft);
    }

    internal static byte[] BindComputeConstants(ShaderPreviewBuffer buffer, ShaderPreviewProgramOperation operation)
    {
        var resolver = new ComputeConstantResolver(operation);
        var data = new byte[(buffer.Size + 15) & ~15];
        PackConstantsInto(data, buffer, in resolver);
        return data;
    }

    internal static void PackConstantsInto<TResolver>(
        Span<byte> data,
        ShaderPreviewBuffer buffer,
        in TResolver resolver,
        ShaderPreviewParameter? unusedParameter = null,
        bool allowSoftConversions = false)
        where TResolver : struct, IConstantValueResolver
    {
        int alignedSize = (buffer.Size + 15) & ~15;
        if (data.Length < alignedSize)
        {
            throw new ArgumentException("Destination buffer is smaller than the aligned constant buffer size.", nameof(data));
        }
        data = data[..alignedSize];
        data.Clear();
        var parameters = buffer.Parameters;
        for (int pIdx = 0; pIdx < parameters.Length; pIdx++)
        {
            var parameter = parameters[pIdx];
            if (ReferenceEquals(parameter, unusedParameter))
            {
                continue;
            }
            // Unity ShaderParamType: 0=Float, 1=Int, 2=Bool, 3=Half (32-bit float in D3D11 CB), 4=Short (32-bit int), 5=UInt.
            if (parameter.Type is not (0 or 1 or 2 or 3 or 4 or 5) || parameter.ArraySize < 1 || parameter.Offset < 0)
            {
                if (allowSoftConversions)
                {
                    continue;
                }
                throw new NotSupportedException($"Unsupported shader parameter format for '{parameter.Name}'.");
            }
            bool isFloatType = parameter.Type is 0 or 3;
            if (parameter.IsMatrix)
            {
                int rowBytes = parameter.Columns * sizeof(float);
                int strideBytes = parameter.Rows * 16;
                if (!isFloatType || parameter.Rows is < 1 or > 4 || parameter.Columns is < 1 or > 4 ||
                    (!allowSoftConversions && (parameter.Rows != 4 || parameter.Columns != 4)) ||
                    parameter.Offset > data.Length - strideBytes ||
                    parameter.ArraySize > (data.Length - parameter.Offset) / strideBytes)
                {
                    if (allowSoftConversions)
                    {
                        continue;
                    }
                    throw new NotSupportedException($"Unsupported shader matrix layout for '{parameter.Name}'.");
                }
                for (int element = 0; element < parameter.ArraySize; element++)
                {
                    var matrix = resolver.ResolveMatrix(parameter.Name, parameter.ArraySize, element);
                    int elemOffset = parameter.Offset + strideBytes * element;
                    if (parameter.Rows == 4 && parameter.Columns == 4)
                    {
                        MemoryMarshal.Write(data[elemOffset..], in matrix);
                    }
                    else
                    {
                        var matrixBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in matrix, 1));
                        for (int r = 0; r < parameter.Rows; r++)
                        {
                            matrixBytes.Slice(r * 16, rowBytes).CopyTo(data.Slice(elemOffset + r * 16, rowBytes));
                        }
                    }
                }
            }
            else
            {
                int length = parameter.Columns * sizeof(float);
                if (parameter.Rows != 1 || parameter.Columns is < 1 or > 4 ||
                    parameter.Offset > data.Length - length || parameter.ArraySize - 1 > (data.Length - length - parameter.Offset) / 16)
                {
                    if (allowSoftConversions)
                    {
                        continue;
                    }
                    throw new NotSupportedException($"Unsupported shader vector layout for '{parameter.Name}'.");
                }
                for (int element = 0; element < parameter.ArraySize; element++)
                {
                    NumericsVector4 value = resolver.ResolveVector(parameter.Name, parameter.ArraySize, element);
                    var destination = data.Slice(parameter.Offset + 16 * element, length);
                    var components = MemoryMarshal.Cast<NumericsVector4, float>(MemoryMarshal.CreateReadOnlySpan(in value, 1));
                    if (isFloatType)
                    {
                        MemoryMarshal.AsBytes(components)[..length].CopyTo(destination);
                    }
                    else
                    {
                        for (int component = 0; component < parameter.Columns; component++)
                        {
                            float integer = components[component];
                            if (parameter.Type == 2)
                            {
                                if (!allowSoftConversions && integer is not (0f or 1f))
                                {
                                    throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires a Boolean.");
                                }
                                BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], integer != 0f ? 1 : 0);
                                continue;
                            }
                            if (parameter.Type == 5)
                            {
                                if (IsRenderingLayerMaskParameter(parameter.Name))
                                {
                                    uint maskBits = BitConverter.SingleToUInt32Bits(integer);
                                    BinaryPrimitives.WriteUInt32LittleEndian(
                                        destination[(component * 4)..],
                                        maskBits == BitConverter.SingleToUInt32Bits(UrpRenderPipelineProvider.AllRenderingLayerBitsFloat)
                                            ? uint.MaxValue
                                            : maskBits);
                                    continue;
                                }
                                if (!float.IsFinite(integer) || (!allowSoftConversions && (MathF.Truncate(integer) != integer || integer < 0 || integer >= 4294967296f)))
                                {
                                    throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires an unsigned 32-bit integer.");
                                }
                                uint uval = integer <= 0f ? 0u : integer >= 4294967295f ? uint.MaxValue : (uint)MathF.Truncate(integer);
                                BinaryPrimitives.WriteUInt32LittleEndian(destination[(component * 4)..], uval);
                                continue;
                            }
                            if (IsRenderingLayerMaskParameter(parameter.Name) &&
                                BitConverter.SingleToUInt32Bits(integer) == BitConverter.SingleToUInt32Bits(UrpRenderPipelineProvider.AllRenderingLayerBitsFloat))
                            {
                                BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], -1);
                                continue;
                            }
                            if (!float.IsFinite(integer) || (!allowSoftConversions && (MathF.Truncate(integer) != integer || integer < int.MinValue || integer >= 2147483648f)))
                            {
                                throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires a 32-bit integer.");
                            }
                            int ival = integer <= int.MinValue ? int.MinValue : integer >= 2147483647f ? int.MaxValue : (int)MathF.Truncate(integer);
                            BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], ival);
                        }
                    }
                }
            }
        }
    }

    private static bool IsRenderingLayerMaskParameter(string name) =>
        name is "_MainLightLayerMask" or "_AdditionalLightsLayerMasks" or "unity_RenderingLayer"
            or HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform;
}
