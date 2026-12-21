using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Shaders.Binding;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    internal static byte[] BindConstants(ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int size, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter) =>
        ShaderConstantBinder.BindConstants(scene, draw, buffer, view, projection, eye, size, size, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);

    internal static byte[] BindConstants(ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int width, int height, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter) =>
        ShaderConstantBinder.BindConstants(scene, draw, buffer, view, projection, eye, width, height, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);

    internal static void BindConstantsInto(Span<byte> destination, ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int size, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter) =>
        ShaderConstantBinder.BindConstantsInto(destination, scene, draw, buffer, view, projection, eye, size, size, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);

    internal static void BindConstantsInto(Span<byte> destination, ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int width, int height, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter) =>
        ShaderConstantBinder.BindConstantsInto(destination, scene, draw, buffer, view, projection, eye, width, height, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);

    internal static bool TryUnwrapInstancedParameterName(string name, out string canonicalName, out bool isElement0) =>
        InstancedParameterUnwrapper.TryUnwrapInstancedParameterName(name, out canonicalName, out isElement0);

    internal static byte[] BindComputeConstants(ShaderPreviewBuffer buffer, ShaderPreviewProgramOperation operation) =>
        ShaderConstantBinder.BindComputeConstants(buffer, operation);

    internal static bool HasAnimatedOperations(IReadOnlyList<ShaderPreviewOperation> operations) =>
        DxbcBytecodeInspector.HasAnimatedOperations(operations);

    internal static bool HasActiveTimeUniform(ShaderPreviewStage stage) =>
        DxbcBytecodeInspector.HasActiveTimeUniform(stage);
}
