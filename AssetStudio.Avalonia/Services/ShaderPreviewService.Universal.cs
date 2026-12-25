using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Binding;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    internal const string CameraOpaqueTexture = UrpPipelineRules.CameraOpaqueTexture;
    internal const string CameraColorTexture = UrpPipelineRules.CameraColorTexture;
    internal const string CameraDepthTexture = UrpPipelineRules.CameraDepthTexture;

    internal static readonly FrozenSet<string> UnsupportedUniversalKeywordSet = UrpPipelineRules.UnsupportedUniversalKeywordSet;

    internal static bool IsCameraDepthInput(string name) =>
        UrpPipelineRules.IsCameraDepthInput(name);

    internal static bool IsCameraColorInput(string name, IReadOnlyDictionary<string, UnityTexEnv> textureSlots, ShaderPreviewReader reader) =>
        UrpPipelineRules.IsCameraColorInput(name, textureSlots, reader);

    internal static bool IsSevereUnsupportedUniversalKeyword(string keyword) =>
        UrpPipelineRules.IsSevereUnsupportedUniversalKeyword(keyword);

    internal static bool HasUniversalSubShader(Shader shader) =>
        UrpPreparationWorkflow.HasUniversalSubShader(shader);

    internal static ShaderPreviewScene PrepareUniversal(Shader shader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, bool sceneCameraTextures, ShaderPreviewSceneCache? cache = null,
        bool? projectLinearColorSpace = null) =>
        UrpPreparationWorkflow.PrepareUniversal(shader, material, loadExternalSources, resolveAsset, cancellationToken, sceneCameraTextures, cache, projectLinearColorSpace);

    internal static (ShaderPreviewScene? Scene, UrpDeferredDiagnostic? Diagnostic) PrepareUniversalWithDeferredDiagnostics(
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        bool sceneCameraTextures,
        Scene3DUrpRendererSettings? urpSettings,
        bool deferredResolveAvailable,
        ShaderPreviewSceneCache? cache = null,
        bool? projectLinearColorSpace = null) =>
        UrpPreparationWorkflow.PrepareUniversalWithDeferredDiagnostics(
            shader, material, loadExternalSources, resolveAsset, cancellationToken, sceneCameraTextures, urpSettings, deferredResolveAvailable, cache, projectLinearColorSpace);

    internal static int ResolveRenderQueue(Material? material, ShaderPreviewSubShader subShader) =>
        ShaderPassFilter.ResolveRenderQueue(material, subShader);

    internal static LegacyShaderPreviewPass PrepareUniversalPassBestMatch(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlySet<string>? allowedRuntimeKeywords = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null) =>
        VariantPairMatcher.PrepareUniversalPassBestMatch(reader, subShader, pass, materialKeywords, values, allowedRuntimeKeywords, isPassCompatible);

    internal static IReadOnlySet<string> ChooseUniversalKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords = null) =>
        VariantPairMatcher.ChooseUniversalKeywords(reader, pass, materialKeywords, allowedRuntimeKeywords);

    internal static int ScoreUniversalVariant(
        IReadOnlySet<string> keywords,
        IReadOnlySet<string> wanted,
        IReadOnlySet<string>? allowedRuntimeKeywords = null) =>
        VariantPairMatcher.ScoreUniversalVariant(keywords, wanted, allowedRuntimeKeywords);

    internal static byte[] ResolveNeutralUniversalFallbackColor(string texturePropertyName) =>
        ShaderDefaultTextureResolver.ResolveNeutralUniversalFallbackColor(texturePropertyName);

    internal static NumericsVector4 DepthParameters(float near, float far) =>
        DrawConstantResolver.DepthParameters(near, far);
}
