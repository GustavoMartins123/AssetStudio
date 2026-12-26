using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    private static ShaderPreviewScene PrepareCore(
        Shader? shader,
        ShaderPreviewReader reader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights,
        RenderPipelineRegistry? pipelineRegistry,
        bool sceneCameraTextures,
        ShaderPreviewSceneCache cache,
        Scene3DShaderPrepareOptions? sceneOptions,
        bool forceLinearSkybox,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null,
        RenderPipelineKind? fallbackPipelineHint = null,
        bool hdrpDecalProjector = false,
        bool urpDecalProjector = false)
    {
        var context = new ShaderPreparationContext(
            shader,
            reader,
            material,
            loadExternalSources,
            resolveAsset,
            cancellationToken,
            lights,
            pipelineRegistry,
            sceneCameraTextures,
            cache,
            sceneOptions,
            forceLinearSkybox,
            isPassCompatible,
            fallbackPipelineHint,
            hdrpDecalProjector,
            urpDecalProjector);
        return ShaderPreparationPipeline.Execute(context);
    }

    internal static NumericsVector4 BuildTextureScaleOffset(UnityTexEnv slot) =>
        PropertyResolutionStage.BuildTextureScaleOffset(slot);

    internal static void ConvertMaterialColorsToLinear(Shader? shader, Dictionary<string, NumericsVector4> values) =>
        PropertyResolutionStage.ConvertMaterialColorsToLinear(shader, values);

    private static ShaderPreviewScene PrepareD3d12DxilCore(
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights,
        ShaderPreviewSceneCache cache,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        bool sceneCameraTextures = false,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null,
        RenderPipelineKind? fallbackPipelineHint = null) =>
        BytecodeExtractionStage.PrepareD3d12DxilScene(
            shader, material, loadExternalSources, resolveAsset, cancellationToken, lights, cache,
            sceneOptions, sceneCameraTextures, isPassCompatible, fallbackPipelineHint);
}
