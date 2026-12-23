using System;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Textures;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    internal static UrpDynamicTextureKind ClassifyUrpDynamicTexture(string name, ShaderPreviewTextureDimension dimension) =>
        ShaderDefaultTextureResolver.ClassifyUrpDynamicTexture(name, dimension);

    internal static bool IsRuntimeRenderTextureReference(
        PPtr<Texture> reference,
        SerializedFile? source,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        CancellationToken token) =>
        ShaderDefaultTextureResolver.IsRuntimeRenderTextureReference(reference, source, loadExternalSources, token);

    internal static ShaderPreviewTexture CreateDeclaredTexture(
        string name,
        string? declared,
        ShaderPreviewTextureDimension dimension,
        bool linearColorSpace = false,
        IRenderPipelineProvider? pipelineProvider = null,
        bool reversedZ = false) =>
        ShaderDefaultTextureResolver.CreateDeclaredTexture(name, declared, dimension, linearColorSpace, pipelineProvider, reversedZ);

    internal static ShaderPreviewTexture CreateClipMask() =>
        ShaderDefaultTextureResolver.CreateClipMask();

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension) =>
        ShaderTextureDecoder.ReadTexture(asset, dimension, linearColorSpace: false, cache: null);

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace) =>
        ShaderTextureDecoder.ReadTexture(asset, dimension, linearColorSpace, cache: null);

    internal static ShaderPreviewTexture ReadTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace, ShaderPreviewSceneCache? cache) =>
        ShaderTextureDecoder.ReadTexture(asset, dimension, linearColorSpace, cache);

    internal static void ValidateTextureDimension(Texture asset, ShaderPreviewTextureDimension dimension) =>
        ShaderTextureDecoder.ValidateTextureDimension(asset, dimension);

    internal static bool ComputeExpectedTextureSrgb(Texture asset, bool effectiveLinear) =>
        ShaderTextureDecoder.ComputeExpectedTextureSrgb(asset, effectiveLinear);

    internal static ShaderPreviewTexture ReadTextureUncached(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace, string? assetCacheKey) =>
        ShaderTextureDecoder.ReadTextureUncached(asset, dimension, linearColorSpace, assetCacheKey, allowDirectMobileCompressed: false);

    internal static bool IsUnityCrunchVersion(int[]? version) =>
        ShaderTextureFallbackDecoder.IsUnityCrunchVersion(version);
}
