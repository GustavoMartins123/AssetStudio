#nullable enable
using System;
using System.IO;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class Scene3DEnvironmentAssetLoader
{
    private readonly AssetsManager _mainAssetsManager;
    private readonly AssetDiskPathResolver _diskPathResolver;
    private readonly EphemeralBundleStore _bundleStore;
    private readonly EphemeralObjectMaterializer _materializer;
    private readonly Scene3DShaderOutcomeTracker _outcomes;

    public Scene3DEnvironmentAssetLoader(
        AssetsManager mainAssetsManager,
        AssetDiskPathResolver diskPathResolver,
        EphemeralBundleStore bundleStore,
        EphemeralObjectMaterializer materializer,
        Scene3DShaderOutcomeTracker outcomes)
    {
        _mainAssetsManager = mainAssetsManager;
        _diskPathResolver = diskPathResolver;
        _bundleStore = bundleStore;
        _materializer = materializer;
        _outcomes = outcomes;
    }

    public ShaderPreviewTexture? TryPrepareTexture(
        Scene3DAssetRef textureRef,
        bool linearColorSpace,
        ShaderPreviewSceneCache? cache,
        CancellationToken cancellationToken,
        out TextureFormat sourceFormat) =>
        TryPrepareTexture(textureRef, linearColorSpace, cache, cancellationToken, out sourceFormat, out _);

    public ShaderPreviewTexture? TryPrepareTexture(
        Scene3DAssetRef textureRef,
        bool linearColorSpace,
        ShaderPreviewSceneCache? cache,
        CancellationToken cancellationToken,
        out TextureFormat sourceFormat,
        out int lightmapFormat)
    {
        sourceFormat = default;
        lightmapFormat = 0;
        cancellationToken.ThrowIfCancellationRequested();
        if (_bundleStore.IsDisposed || !textureRef.IsValid)
        {
            return null;
        }

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        TextureFormat resolvedFormat = default;
        int resolvedLightmapFormat = 0;

        var texture = _bundleStore.ExecuteUnderReadLock<ShaderPreviewTexture?>(() =>
        {
            if (!_diskPathResolver.TryGetAssetSource(textureRef, ClassIDType.UnknownType, out var effectiveFileName, out var indexedOriginalPath))
            {
                return null;
            }

            // Try read-only from main AssetsManager first (fall through to ephemeral if .resS data is unavailable).
            var mainTex = EphemeralObjectMaterializer.TryGetObjectReadOnly<Texture>(
                _mainAssetsManager,
                effectiveFileName,
                textureRef.PathId,
                ClassIDType.UnknownType,
                indexedOriginalPath);
            if (mainTex != null && TryDecodeSceneTexture(mainTex, linearColorSpace, effectiveCache, out var fromMain, out resolvedFormat, out resolvedLightmapFormat))
            {
                return fromMain;
            }

            // Load ephemerally from disk (opens the bundle and its .resS streams).
            var ephemeralTex = _materializer.TryLoadObjectEphemerally<Texture>(
                effectiveFileName,
                textureRef.PathId,
                ClassIDType.UnknownType,
                cancellationToken,
                preferredDiskPath: indexedOriginalPath);

            if (ephemeralTex != null && TryDecodeSceneTexture(ephemeralTex, linearColorSpace, effectiveCache, out var fromEphemeral, out resolvedFormat, out resolvedLightmapFormat))
            {
                return fromEphemeral;
            }

            resolvedFormat = default;
            resolvedLightmapFormat = 0;
            return null;
        }, disposedValue: null);

        sourceFormat = resolvedFormat;
        lightmapFormat = resolvedLightmapFormat;
        return texture;
    }

    public LightProbes? TryLoadLightProbes(
        Scene3DAssetRef probesRef,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_bundleStore.IsDisposed || !probesRef.IsValid)
        {
            return null;
        }

        return _bundleStore.ExecuteUnderReadLock<LightProbes?>(() =>
        {
            if (!_diskPathResolver.TryGetAssetSource(probesRef, ClassIDType.LightProbes, out var effectiveFileName, out var indexedOriginalPath))
            {
                return null;
            }

            var mainProbes = EphemeralObjectMaterializer.TryGetObjectReadOnly<LightProbes>(
                _mainAssetsManager,
                effectiveFileName,
                probesRef.PathId,
                ClassIDType.LightProbes,
                indexedOriginalPath);
            if (mainProbes != null)
            {
                return mainProbes;
            }

            return _materializer.TryLoadObjectEphemerally<LightProbes>(
                effectiveFileName,
                probesRef.PathId,
                ClassIDType.LightProbes,
                cancellationToken,
                preferredDiskPath: indexedOriginalPath);
        }, disposedValue: null);
    }

    private bool TryDecodeSceneTexture(
        Texture texture,
        bool linearColorSpace,
        ShaderPreviewSceneCache cache,
        out ShaderPreviewTexture? decoded,
        out TextureFormat sourceFormat,
        out int lightmapFormat)
    {
        decoded = null;
        sourceFormat = default;
        lightmapFormat = 0;

        ShaderPreviewTextureDimension dimension;
        if (texture is Cubemap cubemap)
        {
            if (cubemap.IsTruncated || cubemap.Image == null)
            {
                return false;
            }
            dimension = ShaderPreviewTextureDimension.Cube;
            sourceFormat = cubemap.Image.m_TextureFormat;
        }
        else if (texture is Texture2D tex2d)
        {
            dimension = ShaderPreviewTextureDimension.Texture2D;
            sourceFormat = tex2d.m_TextureFormat;
            lightmapFormat = tex2d.m_LightmapFormat;
        }
        else
        {
            return false;
        }

        try
        {
            decoded = ShaderPreviewService.ReadTexture(texture, dimension, linearColorSpace, cache);
            return decoded != null;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or IOException or ObjectDisposedException)
        {
            _outcomes.LogWarningOnce(
                $"{texture.assetsFile?.fileName ?? string.Empty}#{texture.m_PathID}",
                "scene-texture-decode-failed",
                $"Real shader view: texture '{texture.m_Name}' ({sourceFormat}) could not be decoded: {ex.Message}");
            decoded = null;
            return false;
        }
    }
}
