#nullable enable
using System;
using System.IO;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.Pipelines;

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
            var file = ResolveProbeFile(probesRef, ClassIDType.LightProbes, cancellationToken);
            return file == null ? null : EphemeralObjectMaterializer.TryMaterializeFromSerializedFileReadOnly<LightProbes>(file, probesRef.PathId);
        }, disposedValue: null);
    }

    public AdaptiveProbeVolumeData? TryLoadAdaptiveProbeVolume(
        Scene3DAssetRef apvRef,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_bundleStore.IsDisposed || !apvRef.IsValid)
        {
            return null;
        }

        return _bundleStore.ExecuteUnderReadLock<AdaptiveProbeVolumeData?>(() =>
        {
            var file = ResolveProbeFile(apvRef, ClassIDType.MonoBehaviour, cancellationToken);
            return file == null ? null : AdvancedSceneEffectsReader.ReadAdaptiveProbeVolumeByPathId(
                file, apvRef.PathId, _mainAssetsManager.TypeTreeStore, cancellationToken);
        }, disposedValue: null);
    }

    public AdvancedSceneEffectsReadResult? TryLoadAdvancedSceneEffects(
        Scene3DAssetRef sceneAnchor,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_bundleStore.IsDisposed || !sceneAnchor.IsValid)
        {
            return null;
        }

        return _bundleStore.ExecuteUnderReadLock<AdvancedSceneEffectsReadResult?>(() =>
        {
            var file = ResolveProbeFile(sceneAnchor, ClassIDType.MonoBehaviour, cancellationToken);
            return file == null ? null : AdvancedSceneEffectsReader.ReadFromFiles(
                [file], _mainAssetsManager.TypeTreeStore, cancellationToken);
        }, disposedValue: null);
    }

    private SerializedFile? ResolveProbeFile(Scene3DAssetRef asset, ClassIDType type, CancellationToken cancellationToken)
    {
        if (!_diskPathResolver.TryGetAssetSource(asset, type, out var fileName, out var originalPath))
        {
            return null;
        }

        string leaf = AssetDiskPathResolver.ExtractLeafFileName(fileName);
        string? referrer = _diskPathResolver.ReferrerOriginalPath;
        if (_mainAssetsManager.TryFindSerializedFile(leaf, originalPath, out var loaded)
            && (loaded.reader != null || loaded.TryGetObject(asset.PathId, out _))
            && (originalPath != null || referrer == null || UnityPlayerScope.IsSamePlayer(referrer, loaded.originalPath)))
        {
            return EphemeralBundleStore.MatchesObjectInfo(loaded, asset.PathId, type) ? loaded : null;
        }

        string? diskPath = originalPath ?? _diskPathResolver.ResolveDiskPathForSerializedFileName(fileName, referrer);
        if (string.IsNullOrWhiteSpace(diskPath))
        {
            return null;
        }

        var entry = _bundleStore.EnsureDiskFileLoaded(diskPath, cancellationToken);
        return entry == null ? null : EphemeralBundleStore.TryFindSerializedFileInEntry(
            entry, leaf, asset.PathId, type, requireFileName: true);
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
            lightmapFormat = cubemap.Image.m_LightmapFormat;
        }
        else if (texture is Texture2D tex2d)
        {
            dimension = ShaderPreviewTextureDimension.Texture2D;
            sourceFormat = tex2d.m_TextureFormat;
            lightmapFormat = tex2d.m_LightmapFormat;
        }
        else if (texture is Texture3D tex3d)
        {
            dimension = ShaderPreviewTextureDimension.Texture3D;
            sourceFormat = tex3d.m_TextureFormat;
            if (sourceFormat == default && tex3d.m_Format != 0)
            {
                if (Texture2DArray.TryMapGraphicsFormatToTextureFormat(tex3d.m_Format, out var mappedFormat))
                {
                    sourceFormat = mappedFormat;
                }
                else if (Enum.IsDefined(typeof(TextureFormat), tex3d.m_Format))
                {
                    sourceFormat = (TextureFormat)tex3d.m_Format;
                }
            }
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
