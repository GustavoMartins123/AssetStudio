#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class Scene3DMaterialPreparer
{
    private sealed class ShaderAssetNotFoundException : Exception;
    private sealed class ShaderReaderIneligibleException : Exception;

    private delegate ShaderPreviewScene AuxiliaryPrepareDelegate(
        Shader shader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options);

    private delegate ShaderPreviewScene AuxiliaryPrepareWithReaderDelegate(
        ShaderPreviewReader reader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options);

    private readonly record struct AuxiliaryMaterialSpec(
        string DisplayLabel,
        string UnavailableReason,
        string UnsupportedReason,
        bool AllowMainFallback,
        bool ForceLinearSkybox,
        bool HdrpDecalProjector,
        bool UrpDecalProjector,
        AuxiliaryPrepareDelegate Prepare,
        AuxiliaryPrepareWithReaderDelegate PrepareWithReader);

    private static readonly AuxiliaryMaterialSpec SkyboxSpec = new(
        DisplayLabel: "skybox",
        UnavailableReason: "skybox-unavailable",
        UnsupportedReason: "skybox-unsupported",
        AllowMainFallback: false,
        ForceLinearSkybox: true,
        HdrpDecalProjector: false,
        UrpDecalProjector: false,
        Prepare: static (shader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareSkyboxForScene3D(shader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts),
        PrepareWithReader: static (reader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareSkyboxForScene3DWithReader(reader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts));

    private static readonly AuxiliaryMaterialSpec UrpDecalSpec = new(
        DisplayLabel: "URP DecalProjector",
        UnavailableReason: "urp-decal-projector-unavailable",
        UnsupportedReason: "urp-decal-projector-unsupported",
        AllowMainFallback: true,
        ForceLinearSkybox: false,
        HdrpDecalProjector: false,
        UrpDecalProjector: true,
        Prepare: static (shader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareUrpDecalProjectorForScene3D(shader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts),
        PrepareWithReader: static (reader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareUrpDecalProjectorForScene3DWithReader(reader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts));

    private static readonly AuxiliaryMaterialSpec HdrpDecalSpec = new(
        DisplayLabel: "HDRP DecalProjector",
        UnavailableReason: "decal-projector-unavailable",
        UnsupportedReason: "decal-projector-unsupported",
        AllowMainFallback: true,
        ForceLinearSkybox: false,
        HdrpDecalProjector: true,
        UrpDecalProjector: false,
        Prepare: static (shader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareHdrpDecalProjectorForScene3D(shader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts),
        PrepareWithReader: static (reader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareHdrpDecalProjectorForScene3DWithReader(reader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts));

    private readonly AssetsManager _mainAssetsManager;
    private readonly AssetDiskPathResolver _diskPathResolver;
    private readonly EphemeralBundleStore _bundleStore;
    private readonly EphemeralObjectMaterializer _materializer;
    private readonly Scene3DDependencyPreloader _preloader;
    private readonly Scene3DTerrainMaterialLoader _terrainLoader;
    private readonly Scene3DShaderOutcomeTracker _outcomes;

    public Scene3DMaterialPreparer(
        AssetsManager mainAssetsManager,
        AssetDiskPathResolver diskPathResolver,
        EphemeralBundleStore bundleStore,
        EphemeralObjectMaterializer materializer,
        Scene3DDependencyPreloader preloader,
        Scene3DTerrainMaterialLoader terrainLoader,
        Scene3DShaderOutcomeTracker outcomes)
    {
        _mainAssetsManager = mainAssetsManager;
        _diskPathResolver = diskPathResolver;
        _bundleStore = bundleStore;
        _materializer = materializer;
        _preloader = preloader;
        _terrainLoader = terrainLoader;
        _outcomes = outcomes;
    }

    public static Dictionary<int, Scene3DLightmapEntry>? BuildSceneLightmapLookup(
        Scene3DPreviewSnapshot snapshot,
        out bool sceneHasShadowmask)
    {
        sceneHasShadowmask = false;
        var envBaseOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, snapshot.Environment);
        if (envBaseOptions?.ScenePipeline != Pipelines.RenderPipelineKind.Hdrp || snapshot.Lightmaps.Count == 0)
        {
            return null;
        }

        var lightmapByIndex = new Dictionary<int, Scene3DLightmapEntry>(snapshot.Lightmaps.Count);
        for (int i = 0; i < snapshot.Lightmaps.Count; i++)
        {
            var lm = snapshot.Lightmaps[i];
            if (lm.ShadowMask.IsValid)
            {
                sceneHasShadowmask = true;
            }
            lightmapByIndex.TryAdd(lm.Index, lm);
        }
        return lightmapByIndex;
    }

    public static Scene3DShaderPrepareOptions? ResolveEffectiveOptions(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        Scene3DShaderPrepareOptions? options,
        bool sceneHasShadowmask,
        Dictionary<int, Scene3DLightmapEntry>? lightmapByIndex) =>
        ResolveEffectiveOptions(snapshot, item, options, sceneHasShadowmask, lightmapByIndex, activeCamera: null);

    public static Scene3DShaderPrepareOptions? ResolveEffectiveOptions(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        Scene3DShaderPrepareOptions? options,
        bool sceneHasShadowmask,
        Dictionary<int, Scene3DLightmapEntry>? lightmapByIndex,
        Scene3DCameraInfo? activeCamera)
    {
        bool inferHdrpLightmap = options == null || ReferenceEquals(options, Scene3DShaderPrepareOptions.Default);
        options = Scene3DShaderPrepareOptions.ForEnvironment(options, snapshot.Environment, activeCamera);
        if (options?.ScenePipeline == Pipelines.RenderPipelineKind.Hdrp && lightmapByIndex != null)
        {
            Scene3DLightmapEntry? matched = inferHdrpLightmap
                && item.LightmapIndex >= 0
                && lightmapByIndex.TryGetValue(item.LightmapIndex, out var entry)
                    ? entry
                    : null;
            options = ApplyHdrpLightmapOptions(options, matched, sceneHasShadowmask);
        }

        return ApplyTerrainMeshOption(snapshot, item, options);
    }

    public static Scene3DShaderPrepareOptions? ResolveSingleEffectiveOptions(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        Scene3DShaderPrepareOptions? options) =>
        ResolveSingleEffectiveOptions(snapshot, item, options, activeCamera: null);

    public static Scene3DShaderPrepareOptions? ResolveSingleEffectiveOptions(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        Scene3DShaderPrepareOptions? options,
        Scene3DCameraInfo? activeCamera)
    {
        bool inferHdrpLightmap = options == null || ReferenceEquals(options, Scene3DShaderPrepareOptions.Default);
        options = Scene3DShaderPrepareOptions.ForEnvironment(options, snapshot.Environment, activeCamera);
        if (options?.ScenePipeline == Pipelines.RenderPipelineKind.Hdrp && snapshot.Lightmaps.Count > 0)
        {
            bool sceneHasShadowmask = false;
            Scene3DLightmapEntry? itemLightmap = null;
            for (int i = 0; i < snapshot.Lightmaps.Count; i++)
            {
                var lm = snapshot.Lightmaps[i];
                if (lm.ShadowMask.IsValid)
                {
                    sceneHasShadowmask = true;
                }
                if (inferHdrpLightmap && item.LightmapIndex >= 0 && lm.Index == item.LightmapIndex)
                {
                    itemLightmap = lm;
                }
            }
            options = ApplyHdrpLightmapOptions(options, itemLightmap, sceneHasShadowmask);
        }

        return ApplyTerrainMeshOption(snapshot, item, options);
    }

    private static Scene3DShaderPrepareOptions ApplyHdrpLightmapOptions(
        Scene3DShaderPrepareOptions options,
        Scene3DLightmapEntry? matchedLightmap,
        bool sceneHasShadowmask)
    {
        if (matchedLightmap is { } matchedLm)
        {
            return options with
            {
                EnableLightmap = matchedLm.ColorLightmap.IsValid,
                EnableDirLightmap = matchedLm.DirLightmap.IsValid,
                EnableShadowmask = matchedLm.ShadowMask.IsValid,
                HasSceneShadowmask = sceneHasShadowmask
            };
        }

        if (sceneHasShadowmask)
        {
            return options with { HasSceneShadowmask = true };
        }

        return options;
    }

    private static Scene3DShaderPrepareOptions? ApplyTerrainMeshOption(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        Scene3DShaderPrepareOptions? options)
    {
        if (item.TerrainDataId.Length != 0 && (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count)
        {
            return (options ?? Scene3DShaderPrepareOptions.Default) with { TerrainMesh = snapshot.UniqueMeshes[item.MeshIndex] };
        }
        return options;
    }

    public PreparedScene3DShaderMaterial? TryPrepareMaterial(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options = null) =>
        TryPrepareMaterial(snapshot, item, cache, cancellationToken, options, activeCamera: null);

    public PreparedScene3DShaderMaterial? TryPrepareMaterial(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        Scene3DCameraInfo? activeCamera)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(cache);
        cancellationToken.ThrowIfCancellationRequested();

        options = ResolveSingleEffectiveOptions(snapshot, item, options, activeCamera);
        if (_bundleStore.IsDisposed)
        {
            return null;
        }

        return _bundleStore.ExecuteUnderReadLock(
            () => PrepareMaterialAlreadyLocked(snapshot, item, cache, cancellationToken, options),
            disposedValue: null);
    }

    public PreparedScene3DShaderMaterial? PrepareMaterialAlreadyLocked(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options) =>
        PrepareMaterialAlreadyLocked(
            snapshot,
            item,
            cache,
            cancellationToken,
            options,
            parentMaterialCache: null,
            preparedMaterialCache: null);

    internal PreparedScene3DShaderMaterial? PrepareMaterialAlreadyLocked(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        ConcurrentDictionary<(string FileKey, long PathId), Material>? parentMaterialCache,
        SingleFlightCache<ShaderContentDigest, PreparedScene3DShaderMaterial?>? preparedMaterialCache,
        ConcurrentDictionary<ShaderPreviewSceneCache.ReaderCacheKey, Lazy<ShaderPreviewReader>>? batchReaderCache = null)
    {
        bool materialLocated = false;
        if (options?.UrpSettings?.RendererFeatures is { Count: > 0 } urpFeatures)
        {
            _outcomes.RecordRendererFeatures(urpFeatures);
        }
        if (snapshot.Environment?.HdrpCustomPasses is { Count: > 0 } hdrpCustomPasses)
        {
            _outcomes.RecordHdrpCustomPasses(hdrpCustomPasses);
        }
        int slot = (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
            ? Math.Max(0, snapshot.UniqueMeshes[item.MeshIndex].FirstSubMesh)
            : 0;

        if (item.MaterialPathId != 0)
        {
            var prepared = TryPrepareMaterialByRef(
                string.IsNullOrEmpty(item.MaterialSourceFileName) ? item.SourceFileName : item.MaterialSourceFileName,
                item.MaterialPathId,
                cache,
                cancellationToken,
                options,
                parentMaterialCache,
                preparedMaterialCache,
                batchReaderCache,
                out materialLocated,
                item.MaterialAssetId);
            if (materialLocated)
            {
                return prepared;
            }
        }
        else if (item.GameObjectPathId != 0)
        {
            var prepared = TryPrepareMaterialFromGameObject(
                item.SourceFileName,
                item.GameObjectPathId,
                slot,
                cache,
                cancellationToken,
                options,
                parentMaterialCache,
                preparedMaterialCache,
                batchReaderCache,
                out materialLocated);
            if (materialLocated)
            {
                return prepared;
            }
        }

        _outcomes.RecordMissingMaterial(item, slot, _diskPathResolver, _bundleStore);
        return null;
    }

    public ShaderPreviewScene? TryPrepareSkyboxMaterial(
        Scene3DEnvironmentInfo environment,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var skyboxRef = environment.SkyboxMaterial;
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, environment);
        if (_bundleStore.IsDisposed || !skyboxRef.IsValid)
        {
            return null;
        }

        return TryPrepareAuxiliaryMaterial(
            SkyboxSpec,
            skyboxRef,
            preferredOriginalPath: null,
            requireStrictSourceLookup: true,
            unavailableKey: skyboxRef.EffectiveUniqueId,
            unavailableMessageBuilder: (file, pathId) =>
                $"Real shader view: could not load skybox material #{pathId} from '{file}'.",
            options,
            cache ?? ShaderPreviewSceneCache.Shared,
            cancellationToken);
    }

    public ShaderPreviewScene? TryPrepareUrpDecalProjectorMaterial(
        Scene3DEnvironmentInfo environment,
        Scene3DHdrpDecalProjectorInfo projector,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null) =>
        TryPrepareDecalProjectorMaterial(UrpDecalSpec, environment, projector, cancellationToken, cache);

    public ShaderPreviewScene? TryPrepareHdrpDecalProjectorMaterial(
        Scene3DEnvironmentInfo environment,
        Scene3DHdrpDecalProjectorInfo projector,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null) =>
        TryPrepareDecalProjectorMaterial(HdrpDecalSpec, environment, projector, cancellationToken, cache);

    private ShaderPreviewScene? TryPrepareDecalProjectorMaterial(
        AuxiliaryMaterialSpec spec,
        Scene3DEnvironmentInfo environment,
        Scene3DHdrpDecalProjectorInfo projector,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(projector);
        cancellationToken.ThrowIfCancellationRequested();

        if (_bundleStore.IsDisposed || projector.MaterialPathId == 0)
        {
            return null;
        }

        string rawFileName = string.IsNullOrEmpty(projector.MaterialSourceFileName)
            ? projector.SourceFileName
            : projector.MaterialSourceFileName;
        var materialRef = new Scene3DAssetRef(rawFileName, projector.MaterialPathId);
        if (!materialRef.IsValid)
        {
            return null;
        }

        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, environment);
        return TryPrepareAuxiliaryMaterial(
            spec,
            materialRef,
            preferredOriginalPath: projector.MaterialOriginalPath,
            requireStrictSourceLookup: false,
            unavailableKey: null,
            unavailableMessageBuilder: (file, pathId) =>
                $"Real shader view: could not load {spec.DisplayLabel} material '{projector.MaterialName}' (#{pathId}) from '{file}'.",
            options,
            cache ?? ShaderPreviewSceneCache.Shared,
            cancellationToken);
    }

    private ShaderPreviewScene? TryPrepareAuxiliaryMaterial(
        AuxiliaryMaterialSpec spec,
        Scene3DAssetRef materialRef,
        string? preferredOriginalPath,
        bool requireStrictSourceLookup,
        string? unavailableKey,
        Func<string, long, string> unavailableMessageBuilder,
        Scene3DShaderPrepareOptions? options,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken)
    {
        return _bundleStore.ExecuteUnderReadLock<ShaderPreviewScene?>(() =>
        {
            string effectiveFileName;
            string? indexedOriginalPath;
            if (requireStrictSourceLookup)
            {
                if (!_diskPathResolver.TryGetAssetSource(materialRef, ClassIDType.Material, out effectiveFileName, out indexedOriginalPath))
                {
                    return null;
                }
            }
            else
            {
                effectiveFileName = materialRef.SourceFileName;
                indexedOriginalPath = preferredOriginalPath;
                if (_diskPathResolver.TryGetAssetSource(materialRef, ClassIDType.Material, out var resolvedFile, out var resolvedPath))
                {
                    effectiveFileName = resolvedFile;
                    indexedOriginalPath ??= resolvedPath;
                }
                if (string.IsNullOrWhiteSpace(effectiveFileName))
                {
                    return null;
                }
            }

            string? effectiveDiskPath = indexedOriginalPath
                ?? (_diskPathResolver.ReferrerOriginalPath != null
                    ? _diskPathResolver.ResolveDiskPathForSerializedFileName(effectiveFileName)
                    : null);
            var mainMaterial = EphemeralObjectMaterializer.TryGetObjectReadOnly<Material>(
                _mainAssetsManager,
                effectiveFileName,
                materialRef.PathId,
                ClassIDType.Material,
                effectiveDiskPath);
            if (mainMaterial != null
                && (mainMaterial.m_Parent == null || mainMaterial.m_Parent.IsNull)
                && mainMaterial.m_Shader != null
                && !mainMaterial.m_Shader.IsNull
                && mainMaterial.assetsFile != null
                && Scene3DDependencyPreloader.AreMaterialTexturesResolvableInMain(_mainAssetsManager, mainMaterial))
            {
                if (options?.TerrainMesh == null
                    && mainMaterial.m_Shader.TryGetAssetsFile(out var mainShaderFile)
                    && mainShaderFile != null
                    && ShaderPreviewService.UsesShaderPreview(mainShaderFile.version))
                {
                    string fileKey = ShaderPreviewSceneCache.BuildSerializedFileKey(mainShaderFile);
                    if (!string.IsNullOrEmpty(fileKey))
                    {
                        long shaderPathId = mainMaterial.m_Shader.m_PathID;
                        var requestedBackend = ShaderPreviewSceneCache.ResolveRequestedBackend();
                        var cachedReader = GetOrAddReaderWithBatchCache(
                            cache,
                            batchReaderCache: null,
                            fileKey,
                            shaderPathId,
                            requestedBackend,
                            _backend =>
                            {
                                bool wasResident = mainShaderFile.TryGetObject(shaderPathId, out _);
                                var loadedShader = EphemeralObjectMaterializer.TryMaterializeFromSerializedFileReadOnly<Shader>(
                                    mainShaderFile,
                                    shaderPathId);
                                if (loadedShader != null && !wasResident)
                                {
                                    _outcomes.IncrementShaderDiskDecode();
                                }
                                return loadedShader;
                            },
                            out _,
                            out _);
                        if (cachedReader != null
                            && ShaderPreviewService.CanPrepareForScene3DWithCachedReader(
                                cachedReader,
                                mainShaderFile.version,
                                options,
                                fallbackPipelineHint: null,
                                forceLinearSkybox: spec.ForceLinearSkybox,
                                hdrpDecalProjector: spec.HdrpDecalProjector,
                                urpDecalProjector: spec.UrpDecalProjector))
                        {
                            return PrepareAuxiliaryMaterialCoreWithReader(
                                spec,
                                cachedReader,
                                mainShaderFile.version,
                                mainMaterial,
                                loadExternalSources: static (_, _) => { },
                                resolveAsset: _materializer.ResolveHandleReadOnlyFromMain,
                                cache,
                                cancellationToken,
                                options);
                        }
                    }
                }

                if (_materializer.TryResolveShaderInMainReadOnly(mainMaterial, out var mainShader)
                    && mainShader != null
                    && Scene3DDependencyPreloader.AreAllExternalAssetsResolvableInMain(_mainAssetsManager, mainMaterial, mainShader))
                {
                    return PrepareAuxiliaryMaterialCore(
                        spec,
                        mainShader,
                        mainMaterial,
                        loadExternalSources: static (_, _) => { },
                        resolveAsset: _materializer.ResolveHandleReadOnlyFromMain,
                        cache,
                        cancellationToken,
                        options);
                }
            }

            var ephemeralMaterial = _materializer.TryLoadObjectEphemerally<Material>(
                effectiveFileName,
                materialRef.PathId,
                ClassIDType.Material,
                cancellationToken,
                preferredDiskPath: indexedOriginalPath);
            if (ephemeralMaterial != null)
            {
                return PrepareAuxiliaryMaterialInEphemeralManager(spec, ephemeralMaterial, cache, cancellationToken, options);
            }

            if (spec.AllowMainFallback
                && mainMaterial != null
                && _materializer.TryResolveShaderInMainReadOnly(mainMaterial, out var fallbackShader)
                && fallbackShader != null)
            {
                return PrepareAuxiliaryMaterialCore(
                    spec,
                    fallbackShader,
                    mainMaterial,
                    loadExternalSources: static (_, _) => { },
                    resolveAsset: _materializer.ResolveHandleReadOnlyFromMain,
                    cache,
                    cancellationToken,
                    options);
            }

            _outcomes.LogWarningOnce(
                unavailableKey ?? $"{effectiveFileName}#{materialRef.PathId}",
                spec.UnavailableReason,
                unavailableMessageBuilder(effectiveFileName, materialRef.PathId));
            return null;
        }, disposedValue: null);
    }

    private ShaderPreviewScene? PrepareAuxiliaryMaterialInEphemeralManager(
        AuxiliaryMaterialSpec spec,
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (material.assetsFile == null)
        {
            _outcomes.RecordDiagnostic(
                Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                spec.UnsupportedReason,
                $"Real shader view: {spec.DisplayLabel} material '{material.m_Name}' has no source serialized file.");
            return null;
        }

        SerializedFile shaderOwnerFile = material.assetsFile;
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners = null;
        if (material.m_Parent != null && !material.m_Parent.IsNull)
        {
            MaterialVariantChainMerger.MergeMaterialVariantInheritanceEphemeral(
                material,
                _materializer,
                ref shaderOwnerFile,
                out texEnvOwners,
                cancellationToken);
        }

        if (material.m_Shader == null || material.m_Shader.IsNull)
        {
            _outcomes.RecordDiagnostic(
                Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                spec.UnsupportedReason,
                $"Real shader view: {spec.DisplayLabel} material '{material.m_Name}' has an empty shader reference.");
            return null;
        }

        var shaderTargetFile = _preloader.TryResolveShaderTargetFileEphemerally(shaderOwnerFile, material.m_Shader, cancellationToken);
        if (shaderTargetFile != null)
        {
            if (!ShaderPreviewService.UsesShaderPreview(shaderTargetFile.version))
            {
                string versionText = shaderTargetFile.version is { Length: > 0 }
                    ? string.Join(".", shaderTargetFile.version)
                    : "<unknown>";
                _outcomes.RecordDiagnostic(
                    Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                    spec.UnsupportedReason,
                    $"Real shader view: {spec.DisplayLabel} material '{material.m_Name}' uses unsupported Unity {versionText} shaders.");
                return null;
            }

            string fileKey = ShaderPreviewSceneCache.BuildSerializedFileKey(shaderTargetFile);
            if (!string.IsNullOrEmpty(fileKey))
            {
                var requestedBackend = ShaderPreviewSceneCache.ResolveRequestedBackend();
                long shaderPathId = material.m_Shader.m_PathID;
                var cachedReader = GetOrAddReaderWithBatchCache(
                    cache,
                    batchReaderCache: null,
                    fileKey,
                    shaderPathId,
                    requestedBackend,
                    _ =>
                    {
                        var loadedShader = _materializer.MaterializeFromEphemeralFile<Shader>(
                            shaderTargetFile,
                            shaderPathId,
                            cacheInFile: false);
                        if (loadedShader != null)
                        {
                            _outcomes.IncrementShaderDiskDecode();
                        }
                        return loadedShader;
                    },
                    out _,
                    out bool missingShaderAsset);

                if (missingShaderAsset)
                {
                    _outcomes.RecordDiagnostic(
                        Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                        spec.UnsupportedReason,
                        $"Real shader view: shader of {spec.DisplayLabel} material '{material.m_Name}' could not be resolved.");
                    return null;
                }

                if (cachedReader != null
                    && ShaderPreviewService.CanPrepareForScene3DWithCachedReader(
                        cachedReader,
                        shaderTargetFile.version,
                        options,
                        fallbackPipelineHint: null,
                        forceLinearSkybox: spec.ForceLinearSkybox,
                        hdrpDecalProjector: spec.HdrpDecalProjector,
                        urpDecalProjector: spec.UrpDecalProjector))
                {
                    _preloader.PreloadMaterialTextureExternalsInEphemeral(material, texEnvOwners, cancellationToken);
                    material.m_Shader.ResetCache();
                    return PrepareAuxiliaryMaterialCoreWithReader(
                        spec,
                        cachedReader,
                        shaderTargetFile.version,
                        material,
                        loadExternalSources: static (_, _) => { },
                        resolveAsset: _materializer.ResolveHandleEphemerally,
                        cache,
                        cancellationToken,
                        options);
                }
            }
        }

        var shader = shaderTargetFile != null
            ? _materializer.MaterializeFromEphemeralFile<Shader>(shaderTargetFile, material.m_Shader.m_PathID, cacheInFile: false)
            : _materializer.ResolvePPtrEphemerally<Shader>(
                shaderOwnerFile,
                material.m_Shader,
                ClassIDType.Shader,
                cacheInFile: false,
                cancellationToken);
        if (shader == null)
        {
            _outcomes.RecordDiagnostic(
                Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                spec.UnsupportedReason,
                $"Real shader view: shader of {spec.DisplayLabel} material '{material.m_Name}' could not be resolved.");
            return null;
        }

        _preloader.PreloadReferencedExternalsInEphemeral(material, shader, texEnvOwners, cancellationToken);
        material.m_Shader.ResetCache();

        return PrepareAuxiliaryMaterialCore(
            spec,
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: _materializer.ResolveHandleEphemerally,
            cache,
            cancellationToken,
            options);
    }

    private ShaderPreviewScene? PrepareAuxiliaryMaterialCoreWithReader(
        AuxiliaryMaterialSpec spec,
        ShaderPreviewReader reader,
        int[] unityVersion,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShaderPreviewService.UsesShaderPreview(unityVersion))
        {
            string versionText = unityVersion is { Length: > 0 }
                ? string.Join(".", unityVersion)
                : "<unknown>";
            _outcomes.RecordDiagnostic(
                Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                spec.UnsupportedReason,
                $"Real shader view: {spec.DisplayLabel} material '{material.m_Name}' uses unsupported Unity {versionText} shaders.");
            return null;
        }

        try
        {
            return spec.PrepareWithReader(reader, material, loadExternalSources, resolveAsset, cache, cancellationToken, options);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            _outcomes.LogWarningOnce(
                Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                spec.UnsupportedReason,
                $"Real shader view: {spec.DisplayLabel} material '{material.m_Name}' could not be prepared: {ex.Message}");
            return null;
        }
    }

    private ShaderPreviewScene? PrepareAuxiliaryMaterialCore(
        AuxiliaryMaterialSpec spec,
        Shader shader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            string versionText = shader.version is { Length: > 0 }
                ? string.Join(".", shader.version)
                : "<unknown>";
            _outcomes.RecordDiagnostic(
                Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                spec.UnsupportedReason,
                $"Real shader view: {spec.DisplayLabel} material '{material.m_Name}' uses unsupported Unity {versionText} shaders.");
            return null;
        }

        try
        {
            return spec.Prepare(shader, material, loadExternalSources, resolveAsset, cache, cancellationToken, options);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            _outcomes.LogWarningOnce(
                Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
                spec.UnsupportedReason,
                $"Real shader view: {spec.DisplayLabel} material '{material.m_Name}' could not be prepared: {ex.Message}");
            return null;
        }
    }

    private ShaderPreviewReader? GetOrAddReaderWithBatchCache(
        ShaderPreviewSceneCache cache,
        ConcurrentDictionary<ShaderPreviewSceneCache.ReaderCacheKey, Lazy<ShaderPreviewReader>>? batchReaderCache,
        string fileKey,
        long shaderPathId,
        ShaderPreviewBackendKind requestedBackend,
        Func<ShaderPreviewBackendKind, Shader?> loadShader,
        out ShaderPreviewBackendKind effectiveBackend,
        out bool missingShaderAsset)
    {
        var initialBackend = cache.ResolveEffectiveBackendForKey(fileKey, shaderPathId, requestedBackend);
        var readerKey = new ShaderPreviewSceneCache.ReaderCacheKey(fileKey, shaderPathId, initialBackend);
        missingShaderAsset = false;
        bool loadedVulkanOnly = false;

        ShaderPreviewReader LoadThroughCache() =>
            cache.GetOrAddReader(readerKey, () =>
            {
                var loadedShader = loadShader(initialBackend);
                if (loadedShader == null)
                {
                    throw new ShaderAssetNotFoundException();
                }

                if (loadedShader.platforms != null
                    && Array.IndexOf(loadedShader.platforms, ShaderCompilerPlatform.D3D11) < 0
                    && Array.IndexOf(loadedShader.platforms, ShaderCompilerPlatform.Vulkan) < 0
                    && Array.IndexOf(loadedShader.platforms, ShaderCompilerPlatform.D3D12) >= 0)
                {
                    throw new ShaderReaderIneligibleException();
                }

                var resolved = ShaderPreviewSceneCache.ResolveEffectiveReaderBackend(loadedShader, initialBackend);
                if (resolved == ShaderPreviewBackendKind.Vulkan
                    && loadedShader.platforms != null
                    && Array.IndexOf(loadedShader.platforms, ShaderCompilerPlatform.D3D11) < 0)
                {
                    loadedVulkanOnly = true;
                    cache.MarkVulkanOnly(fileKey, shaderPathId);
                }

                return ShaderPreviewSceneCache.ReadForPreview(loadedShader, resolved);
            });

        ShaderPreviewReader? cachedReader;
        try
        {
            if (batchReaderCache == null)
            {
                cachedReader = LoadThroughCache();
            }
            else
            {
                var createdLazy = new Lazy<ShaderPreviewReader>(LoadThroughCache, LazyThreadSafetyMode.ExecutionAndPublication);
                var activeLazy = batchReaderCache.GetOrAdd(readerKey, createdLazy);
                bool isOwner = ReferenceEquals(activeLazy, createdLazy);
                try
                {
                    cachedReader = activeLazy.Value;
                }
                catch
                {
                    if (isOwner)
                    {
                        batchReaderCache.TryRemove(
                            new KeyValuePair<ShaderPreviewSceneCache.ReaderCacheKey, Lazy<ShaderPreviewReader>>(readerKey, createdLazy));
                    }
                    throw;
                }
            }
        }
        catch (ShaderAssetNotFoundException)
        {
            effectiveBackend = initialBackend;
            missingShaderAsset = true;
            return null;
        }
        catch (Exception ex) when (ex is ShaderReaderIneligibleException or NotSupportedException)
        {
            effectiveBackend = initialBackend;
            return null;
        }

        if (loadedVulkanOnly && initialBackend != ShaderPreviewBackendKind.Vulkan && cachedReader != null)
        {
            var vulkanAliasKey = new ShaderPreviewSceneCache.ReaderCacheKey(fileKey, shaderPathId, ShaderPreviewBackendKind.Vulkan);
            cache.TryAddReaderAlias(vulkanAliasKey, cachedReader);
            batchReaderCache?.TryAdd(vulkanAliasKey, new Lazy<ShaderPreviewReader>(cachedReader));
            effectiveBackend = ShaderPreviewBackendKind.Vulkan;
        }
        else
        {
            effectiveBackend = cache.ResolveEffectiveBackendForKey(fileKey, shaderPathId, initialBackend);
        }

        return cachedReader;
    }

    private PreparedScene3DShaderMaterial? TryPrepareMaterialByRef(
        string? materialFileName,
        long materialPathId,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        ConcurrentDictionary<(string FileKey, long PathId), Material>? parentMaterialCache,
        SingleFlightCache<ShaderContentDigest, PreparedScene3DShaderMaterial?>? preparedMaterialCache,
        ConcurrentDictionary<ShaderPreviewSceneCache.ReaderCacheKey, Lazy<ShaderPreviewReader>>? batchReaderCache,
        out bool materialLocated,
        string? materialAssetId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        materialLocated = false;
        var materialRef = new Scene3DAssetRef(materialFileName ?? string.Empty, materialPathId, materialAssetId ?? string.Empty);
        if (!materialRef.IsValid || !_diskPathResolver.TryGetAssetSource(materialRef, ClassIDType.Material, out var effectiveFileName, out var indexedOriginalPath))
        {
            return null;
        }

        string? effectiveDiskPath = indexedOriginalPath
            ?? (_diskPathResolver.ReferrerOriginalPath != null
                ? _diskPathResolver.ResolveDiskPathForSerializedFileName(effectiveFileName)
                : null);

        // Fast path: check read-only if material and all referenced shaders/textures are already resolvable in main.
        var mainMaterial = EphemeralObjectMaterializer.TryGetObjectReadOnly<Material>(
            _mainAssetsManager,
            effectiveFileName,
            materialPathId,
            ClassIDType.Material,
            effectiveDiskPath);
        if (mainMaterial != null)
        {
            if (TryResolveMaterialInMainManagerReadOnly(mainMaterial, cache, cancellationToken, options, preparedMaterialCache, batchReaderCache, out var preparedFromMain))
            {
                materialLocated = true;
                return preparedFromMain;
            }
        }

        // Persistent session-scoped ephemeral disk path: open only the material file and its directly referenced bundles.
        var ephemeralMaterial = _materializer.TryLoadObjectEphemerally<Material>(
            effectiveFileName,
            materialPathId,
            ClassIDType.Material,
            cancellationToken,
            preferredDiskPath: effectiveDiskPath);
        if (ephemeralMaterial != null)
        {
            materialLocated = true;
            return PrepareMaterialInEphemeralManager(ephemeralMaterial, cache, cancellationToken, options, parentMaterialCache, preparedMaterialCache, batchReaderCache);
        }

        // Final fallback for pure in-memory SerializedFiles (no disk path) where partial externals may exist in main.
        if (mainMaterial != null)
        {
            materialLocated = true;
            return PrepareMaterialFromMainFallback(mainMaterial, cache, cancellationToken, options);
        }

        return null;
    }

    private PreparedScene3DShaderMaterial? TryPrepareMaterialFromGameObject(
        string? sourceFileName,
        long gameObjectPathId,
        int materialSlot,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        ConcurrentDictionary<(string FileKey, long PathId), Material>? parentMaterialCache,
        SingleFlightCache<ShaderContentDigest, PreparedScene3DShaderMaterial?>? preparedMaterialCache,
        ConcurrentDictionary<ShaderPreviewSceneCache.ReaderCacheKey, Lazy<ShaderPreviewReader>>? batchReaderCache,
        out bool materialLocated)
    {
        cancellationToken.ThrowIfCancellationRequested();
        materialLocated = false;
        if (gameObjectPathId == 0)
        {
            return null;
        }

        string? scopedGoPath = _diskPathResolver.ReferrerOriginalPath != null
            ? _diskPathResolver.ResolveDiskPathForSerializedFileName(sourceFileName)
            : null;

        // Try read-only from main AssetsManager first (materializing only the single GameObject and its Renderer).
        var mainGo = EphemeralObjectMaterializer.TryGetObjectReadOnly<GameObject>(
            _mainAssetsManager,
            sourceFileName,
            gameObjectPathId,
            ClassIDType.GameObject,
            scopedGoPath);
        if (mainGo != null
            && _materializer.TryExtractRendererMaterialRefReadOnly(mainGo, materialSlot, out var mainRendererFile, out var mainMatRef))
        {
            var reference = Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(mainRendererFile, mainMatRef.m_FileID, mainMatRef.m_PathID);
            return TryPrepareMaterialByRef(
                reference.SourceFileName,
                reference.PathId,
                cache,
                cancellationToken,
                options,
                parentMaterialCache,
                preparedMaterialCache,
                batchReaderCache,
                out materialLocated,
                reference.AssetUniqueId);
        }

        // Otherwise load just the GameObject and its single Renderer component ephemerally from disk.
        var ephemeralGo = _materializer.TryLoadObjectEphemerally<GameObject>(
            sourceFileName,
            gameObjectPathId,
            ClassIDType.GameObject,
            cancellationToken,
            preferredDiskPath: scopedGoPath);
        if (ephemeralGo == null
            || !_materializer.TryExtractRendererMaterialRefEphemeral(ephemeralGo, materialSlot, cancellationToken, out var ephemeralRendererFile, out var ephemeralMatRef))
        {
            return null;
        }

        var ephemeralMaterial = _materializer.ResolvePPtrEphemerally<Material>(
            ephemeralRendererFile,
            ephemeralMatRef,
            ClassIDType.Material,
            cacheInFile: false,
            cancellationToken);
        if (ephemeralMaterial == null)
        {
            return null;
        }

        materialLocated = true;
        return PrepareMaterialInEphemeralManager(ephemeralMaterial, cache, cancellationToken, options, parentMaterialCache, preparedMaterialCache, batchReaderCache);
    }

    private bool TryResolveMaterialInMainManagerReadOnly(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        SingleFlightCache<ShaderContentDigest, PreparedScene3DShaderMaterial?>? preparedMaterialCache,
        ConcurrentDictionary<ShaderPreviewSceneCache.ReaderCacheKey, Lazy<ShaderPreviewReader>>? batchReaderCache,
        out PreparedScene3DShaderMaterial? result)
    {
        result = null;
        // Material Variants with m_Parent are resolved in the ephemeral path so parent properties
        // can be merged without mutating objects owned by the main AssetsManager.
        if ((material.m_Parent != null && !material.m_Parent.IsNull)
            || material.m_Shader == null
            || material.m_Shader.IsNull
            || material.assetsFile == null)
        {
            return false;
        }

        if (!Scene3DDependencyPreloader.AreMaterialTexturesResolvableInMain(_mainAssetsManager, material))
        {
            return false;
        }

        if (options?.TerrainMesh == null
            && material.m_Shader.TryGetAssetsFile(out var shaderFile)
            && shaderFile != null
            && ShaderPreviewService.UsesShaderPreview(shaderFile.version))
        {
            string fileKey = ShaderPreviewSceneCache.BuildSerializedFileKey(shaderFile);
            if (!string.IsNullOrEmpty(fileKey))
            {
                long shaderPathId = material.m_Shader.m_PathID;
                var requestedBackend = ShaderPreviewSceneCache.ResolveRequestedBackend();
                var cachedReader = GetOrAddReaderWithBatchCache(
                    cache,
                    batchReaderCache,
                    fileKey,
                    shaderPathId,
                    requestedBackend,
                    _backend =>
                    {
                        bool wasResident = shaderFile.TryGetObject(shaderPathId, out _);
                        var loadedShader = EphemeralObjectMaterializer.TryMaterializeFromSerializedFileReadOnly<Shader>(
                            shaderFile,
                            shaderPathId);
                        if (loadedShader != null && !wasResident)
                        {
                            _outcomes.IncrementShaderDiskDecode();
                        }
                        return loadedShader;
                    },
                    out var effectiveBackend,
                    out bool missingShaderAsset);
                if (missingShaderAsset)
                {
                    return false;
                }

                if (cachedReader != null
                    && ShaderPreviewService.CanPrepareForScene3DWithCachedReader(cachedReader, shaderFile.version, options))
                {
                    result = GetOrPrepareSharedMaterial(
                        preparedMaterialCache,
                        fileKey,
                        shaderPathId,
                        effectiveBackend,
                        shaderFile.version,
                        material,
                        texEnvOwners: null,
                        options,
                        () => PrepareMaterialCoreWithReader(
                            cachedReader,
                            shaderFile.version,
                            material,
                            loadExternalSources: static (_, _) => { },
                            resolveAsset: _materializer.ResolveHandleReadOnlyFromMain,
                            cache,
                            cancellationToken,
                            options));
                    return true;
                }
            }
        }

        if (!_materializer.TryResolveShaderInMainReadOnly(material, out var shader) || shader == null)
        {
            return false;
        }

        if (!Scene3DDependencyPreloader.AreAllExternalAssetsResolvableInMain(_mainAssetsManager, material, shader))
        {
            return false;
        }

        var fallbackBackend = ShaderPreviewSceneCache.ResolveEffectiveReaderBackend(shader);
        string shaderFileKey = ShaderPreviewSceneCache.BuildSerializedFileKey(shader.assetsFile);
        result = GetOrPrepareSharedMaterial(
            preparedMaterialCache,
            shaderFileKey,
            shader.m_PathID,
            fallbackBackend,
            shader.version,
            material,
            texEnvOwners: null,
            options,
            () => PrepareMaterialCore(
                shader,
                material,
                loadExternalSources: static (_, _) => { },
                resolveAsset: _materializer.ResolveHandleReadOnlyFromMain,
                cache,
                cancellationToken,
                options));
        return true;
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialFromMainFallback(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        if (!_materializer.TryResolveShaderInMainReadOnly(material, out var shader) || shader == null)
        {
            RecordMissingShader(material, "Shader asset could not be resolved; falling back to PBR approximation.");
            return null;
        }

        return PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: _materializer.ResolveHandleReadOnlyFromMain,
            cache,
            cancellationToken,
            options);
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialInEphemeralManager(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        ConcurrentDictionary<(string FileKey, long PathId), Material>? parentMaterialCache,
        SingleFlightCache<ShaderContentDigest, PreparedScene3DShaderMaterial?>? preparedMaterialCache,
        ConcurrentDictionary<ShaderPreviewSceneCache.ReaderCacheKey, Lazy<ShaderPreviewReader>>? batchReaderCache)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (material.assetsFile == null)
        {
            RecordMissingShader(material, "Material has no source serialized file; falling back to PBR approximation.");
            return null;
        }

        SerializedFile shaderOwnerFile = material.assetsFile;
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners = null;
        if (material.m_Parent != null && !material.m_Parent.IsNull)
        {
            MaterialVariantChainMerger.MergeMaterialVariantInheritanceEphemeral(
                material,
                _materializer,
                ref shaderOwnerFile,
                out texEnvOwners,
                parentMaterialCache,
                cancellationToken);
        }

        if (material.m_Shader == null || material.m_Shader.IsNull)
        {
            RecordMissingShader(material, "Material has an empty shader reference; falling back to PBR approximation.");
            return null;
        }

        // Fast path: resolve target SerializedFile + PathID and check/populate ShaderPreviewSceneCache
        // with single-flight deduplication before deserializing a multi-megabyte Shader blob from disk.
        var requestedBackend = ShaderPreviewSceneCache.ResolveRequestedBackend();
        var shaderTargetFile = _preloader.TryResolveShaderTargetFileEphemerally(shaderOwnerFile, material.m_Shader, cancellationToken);
        if (shaderTargetFile != null && options?.TerrainMesh == null)
        {
            if (!ShaderPreviewService.UsesShaderPreview(shaderTargetFile.version))
            {
                RecordUnsupportedUnityVersion(material.m_Name, null, shaderTargetFile.version);
                return null;
            }

            string fileKey = ShaderPreviewSceneCache.BuildSerializedFileKey(shaderTargetFile);
            if (!string.IsNullOrEmpty(fileKey))
            {
                long shaderPathId = material.m_Shader.m_PathID;
                var cachedReader = GetOrAddReaderWithBatchCache(
                    cache,
                    batchReaderCache,
                    fileKey,
                    shaderPathId,
                    requestedBackend,
                    _ =>
                    {
                        var loadedShader = _materializer.MaterializeFromEphemeralFile<Shader>(
                            shaderTargetFile,
                            shaderPathId,
                            cacheInFile: false);
                        if (loadedShader != null)
                        {
                            _outcomes.IncrementShaderDiskDecode();
                        }
                        return loadedShader;
                    },
                    out var effectiveBackend,
                    out bool missingShaderAsset);

                if (missingShaderAsset)
                {
                    RecordMissingShader(material, "Shader asset could not be resolved; falling back to PBR approximation.");
                    return null;
                }

                if (cachedReader != null
                    && ShaderPreviewService.CanPrepareForScene3DWithCachedReader(cachedReader, shaderTargetFile.version, options))
                {
                    _preloader.PreloadMaterialTextureExternalsInEphemeral(material, texEnvOwners, cancellationToken);
                    material.m_Shader.ResetCache();
                    return GetOrPrepareSharedMaterial(
                        preparedMaterialCache,
                        fileKey,
                        shaderPathId,
                        effectiveBackend,
                        shaderTargetFile.version,
                        material,
                        texEnvOwners,
                        options,
                        () => PrepareMaterialCoreWithReader(
                            cachedReader,
                            shaderTargetFile.version,
                            material,
                            loadExternalSources: static (_, _) => { },
                            resolveAsset: _materializer.ResolveHandleEphemerally,
                            cache,
                            cancellationToken,
                            options));
                }
            }
        }

        var shader = shaderTargetFile != null
            ? _materializer.MaterializeFromEphemeralFile<Shader>(shaderTargetFile, material.m_Shader.m_PathID, cacheInFile: false)
            : _materializer.ResolvePPtrEphemerally<Shader>(
                shaderOwnerFile,
                material.m_Shader,
                ClassIDType.Shader,
                cacheInFile: false,
                cancellationToken);
        if (shader == null)
        {
            RecordMissingShader(material, "Shader asset could not be resolved; falling back to PBR approximation.");
            return null;
        }
        _outcomes.IncrementShaderDiskDecode();

        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            string shaderLabel = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name) ? shader.m_ParsedForm.m_Name : shader.m_Name;
            RecordUnsupportedUnityVersion(material.m_Name, shaderLabel, shader.version);
            return null;
        }

        _preloader.PreloadReferencedExternalsInEphemeral(material, shader, texEnvOwners, cancellationToken);
        material.m_Shader.ResetCache();

        string resolvedShaderFileKey = ShaderPreviewSceneCache.BuildSerializedFileKey(shader.assetsFile);
        return GetOrPrepareSharedMaterial(
            preparedMaterialCache,
            resolvedShaderFileKey,
            shader.m_PathID,
            ShaderPreviewSceneCache.ResolveEffectiveReaderBackend(shader, requestedBackend),
            shader.version,
            material,
            texEnvOwners,
            options,
            () => PrepareMaterialCore(
                shader,
                material,
                loadExternalSources: static (_, _) => { },
                resolveAsset: _materializer.ResolveHandleEphemerally,
                cache,
                cancellationToken,
                options));
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialCore(
        Shader shader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options = null)
    {
        string shaderLabel = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name) ? shader.m_ParsedForm.m_Name : shader.m_Name;

        ShaderPreviewScene Prepare(Shader program, Material? template, Scene3DShaderPrepareOptions? settings) =>
            ShaderPreviewService.PrepareForScene3D(
                program,
                template,
                loadExternalSources,
                resolveAsset,
                cancellationToken,
                cache: cache,
                sceneOptions: settings,
                isPassCompatible: D3D11ShaderPreviewRenderer.SupportsScenePassVariant);

        return FinalizePreparedMaterialScene(
            material,
            shaderLabel,
            shader.version,
            () => options?.TerrainMesh != null
                ? _terrainLoader.PrepareTerrainMaterial(shader, material, options, cache, Prepare, cancellationToken)
                : Prepare(shader, material, options),
            cancellationToken);
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialCoreWithReader(
        ShaderPreviewReader reader,
        int[] unityVersion,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options = null) =>
        FinalizePreparedMaterialScene(
            material,
            reader.Name,
            unityVersion,
            () => ShaderPreviewService.PrepareForScene3DWithReader(
                reader,
                material,
                loadExternalSources,
                resolveAsset,
                cancellationToken,
                cache: cache,
                sceneOptions: options,
                isPassCompatible: D3D11ShaderPreviewRenderer.SupportsScenePassVariant),
            cancellationToken);

    private PreparedScene3DShaderMaterial? GetOrPrepareSharedMaterial(
        SingleFlightCache<ShaderContentDigest, PreparedScene3DShaderMaterial?>? preparedMaterialCache,
        string shaderFileKey,
        long shaderPathId,
        ShaderPreviewBackendKind backend,
        int[]? unityVersion,
        Material material,
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        Scene3DShaderPrepareOptions? options,
        Func<PreparedScene3DShaderMaterial?> produce)
    {
        if (preparedMaterialCache == null
            || options?.TerrainMesh != null
            || options?.TerrainLayers != null
            || string.IsNullOrEmpty(shaderFileKey))
        {
            return produce();
        }

        ShaderContentDigest key = ComputePreparedMaterialDigest(
            shaderFileKey,
            shaderPathId,
            backend,
            unityVersion,
            material,
            texEnvOwners,
            options);
        long startTicks = Stopwatch.GetTimestamp();
        PreparedScene3DShaderMaterial? result = preparedMaterialCache.GetOrAddConditional(
            key,
            _ =>
            {
                var produced = produce();
                return (ShouldCache: produced != null, Value: produced);
            },
            out bool wasCacheHit,
            out bool wasCoalesced);

        if (result != null && (wasCacheHit || wasCoalesced))
        {
            string? fallbackReason = result.FallbackNotes is { Count: > 0 } notes ? string.Join("; ", notes) : null;
            _outcomes.RecordShaderOutcome(material.m_Name, result.Scene.ShaderName, result.FallbackKind, fallbackReason);
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.MaterialPreparation,
                Stopwatch.GetTimestamp() - startTicks,
                cacheHit: wasCacheHit,
                coalesced: wasCoalesced);
        }

        return result;
    }

    private static ShaderContentDigest ComputePreparedMaterialDigest(
        string shaderFileKey,
        long shaderPathId,
        ShaderPreviewBackendKind backend,
        int[]? unityVersion,
        Material material,
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        Scene3DShaderPrepareOptions? options)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendUtf8(shaderFileKey);
        builder.AppendInt64(shaderPathId);
        builder.AppendInt32((int)backend);
        if (unityVersion != null)
        {
            builder.AppendInt32(unityVersion.Length);
            for (int i = 0; i < unityVersion.Length; i++)
            {
                builder.AppendInt32(unityVersion[i]);
            }
        }
        else
        {
            builder.AppendInt32(-1);
        }

        builder.AppendBool(material.m_EnableInstancingVariants);
        builder.AppendInt32(material.m_CustomRenderQueue);
        builder.AppendDigest(ShaderContentDigest.ComputeStringsCanonical(material.m_ValidKeywords));
        builder.AppendDigest(ShaderContentDigest.ComputeStringsCanonical(material.m_InvalidKeywords));
        builder.AppendDigest(ShaderContentDigest.ComputeStringsCanonical(material.disabledShaderPasses));
        AppendSortedStringPairs(builder, material.stringTagMap);

        var props = material.m_SavedProperties;
        if (props != null)
        {
            AppendSortedFloats(builder, props.m_Floats);
            AppendSortedInts(builder, props.m_Ints);
            AppendSortedColors(builder, props.m_Colors);
            AppendSortedTexEnvs(builder, props.m_TexEnvs, material.assetsFile, texEnvOwners);
        }
        else
        {
            builder.AppendByte(0);
        }

        AppendPrepareOptions(builder, options);
        return builder.Finish();
    }

    private static void AppendSortedStringPairs(ShaderDigestBuilder builder, KeyValuePair<string, string>[]? pairs)
    {
        if (pairs == null || pairs.Length == 0)
        {
            builder.AppendInt32(0);
            return;
        }

        var indexed = new (string Key, int Index, string Value)[pairs.Length];
        for (int i = 0; i < pairs.Length; i++)
        {
            indexed[i] = (pairs[i].Key ?? string.Empty, i, pairs[i].Value ?? string.Empty);
        }
        Array.Sort(indexed, static (a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });
        builder.AppendInt32(indexed.Length);
        for (int i = 0; i < indexed.Length; i++)
        {
            builder.AppendUtf8(indexed[i].Key);
            builder.AppendUtf8(indexed[i].Value);
        }
    }

    private static void AppendSortedFloats(ShaderDigestBuilder builder, KeyValuePair<string, float>[]? pairs)
    {
        if (pairs == null || pairs.Length == 0)
        {
            builder.AppendInt32(0);
            return;
        }

        var indexed = new (string Key, int Index, float Value)[pairs.Length];
        for (int i = 0; i < pairs.Length; i++)
        {
            indexed[i] = (pairs[i].Key ?? string.Empty, i, pairs[i].Value);
        }
        Array.Sort(indexed, static (a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });
        builder.AppendInt32(indexed.Length);
        for (int i = 0; i < indexed.Length; i++)
        {
            builder.AppendUtf8(indexed[i].Key);
            builder.AppendInt32(BitConverter.SingleToInt32Bits(indexed[i].Value));
        }
    }

    private static void AppendSortedInts(ShaderDigestBuilder builder, KeyValuePair<string, int>[]? pairs)
    {
        if (pairs == null || pairs.Length == 0)
        {
            builder.AppendInt32(0);
            return;
        }

        var indexed = new (string Key, int Index, int Value)[pairs.Length];
        for (int i = 0; i < pairs.Length; i++)
        {
            indexed[i] = (pairs[i].Key ?? string.Empty, i, pairs[i].Value);
        }
        Array.Sort(indexed, static (a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });
        builder.AppendInt32(indexed.Length);
        for (int i = 0; i < indexed.Length; i++)
        {
            builder.AppendUtf8(indexed[i].Key);
            builder.AppendInt32(indexed[i].Value);
        }
    }

    private static void AppendSortedColors(ShaderDigestBuilder builder, KeyValuePair<string, Color>[]? pairs)
    {
        if (pairs == null || pairs.Length == 0)
        {
            builder.AppendInt32(0);
            return;
        }

        var indexed = new (string Key, int Index, Color Value)[pairs.Length];
        for (int i = 0; i < pairs.Length; i++)
        {
            indexed[i] = (pairs[i].Key ?? string.Empty, i, pairs[i].Value);
        }
        Array.Sort(indexed, static (a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });
        builder.AppendInt32(indexed.Length);
        for (int i = 0; i < indexed.Length; i++)
        {
            var c = indexed[i].Value;
            builder.AppendUtf8(indexed[i].Key);
            builder.AppendInt32(BitConverter.SingleToInt32Bits(c.R));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(c.G));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(c.B));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(c.A));
        }
    }

    private static void AppendSortedTexEnvs(
        ShaderDigestBuilder builder,
        KeyValuePair<string, UnityTexEnv>[]? pairs,
        SerializedFile? materialFile,
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners)
    {
        if (pairs == null || pairs.Length == 0)
        {
            builder.AppendInt32(0);
            return;
        }

        var indexed = new (string Key, int Index, UnityTexEnv? Value)[pairs.Length];
        for (int i = 0; i < pairs.Length; i++)
        {
            indexed[i] = (pairs[i].Key ?? string.Empty, i, pairs[i].Value);
        }
        Array.Sort(indexed, static (a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });
        builder.AppendInt32(indexed.Length);
        for (int i = 0; i < indexed.Length; i++)
        {
            var env = indexed[i].Value;
            builder.AppendUtf8(indexed[i].Key);
            if (env == null)
            {
                builder.AppendBool(false);
                continue;
            }
            builder.AppendBool(true);
            builder.AppendInt32(BitConverter.SingleToInt32Bits(env.m_Scale.X));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(env.m_Scale.Y));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(env.m_Offset.X));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(env.m_Offset.Y));
            var texPtr = env.m_Texture;
            if (texPtr == null || texPtr.IsNull)
            {
                builder.AppendBool(false);
                continue;
            }
            builder.AppendBool(true);
            SerializedFile? ownerFile = texEnvOwners != null && texEnvOwners.TryGetValue(env, out var inheritedOwner)
                ? inheritedOwner
                : materialFile;
            SerializedFile? targetFile = texPtr.TryGetAssetsFile(out var resolvedFile) ? resolvedFile : null;
            builder.AppendUtf8(ShaderPreviewSceneCache.BuildSerializedFileKey(targetFile ?? ownerFile));
            builder.AppendInt32(targetFile != null ? 0 : texPtr.m_FileID);
            builder.AppendInt64(texPtr.m_PathID);
        }
    }

    private static void AppendPrepareOptions(ShaderDigestBuilder builder, Scene3DShaderPrepareOptions? options)
    {
        if (options == null)
        {
            builder.AppendBool(false);
            return;
        }
        builder.AppendBool(true);
        builder.AppendBool(options.EnableShadows);
        builder.AppendBool(options.UseMainLightShadowCascades);
        builder.AppendBool(options.EnableAdditionalLights);
        builder.AppendBool(options.EnableLightmap);
        builder.AppendBool(options.EnableDirLightmap);
        builder.AppendBool(options.EnableShadowmask);
        builder.AppendInt32(options.FogMode);
        builder.AppendInt32(options.ScenePipeline.HasValue ? (int)options.ScenePipeline.Value : -1);
        builder.AppendByte(options.Use2DRenderer.HasValue ? (options.Use2DRenderer.Value ? (byte)2 : (byte)1) : (byte)0);
        builder.AppendByte(options.ProjectLinearColorSpace.HasValue ? (options.ProjectLinearColorSpace.Value ? (byte)2 : (byte)1) : (byte)0);
        builder.AppendInt32(options.AdditionalLightCount);
        builder.AppendInt32(options.ReflectionProbeCount);
        builder.AppendBool(options.HasHeightFogVolumes);
        builder.AppendBool(options.HasSceneShadowmask);
        builder.AppendInt32(options.RendererIndex);
        builder.AppendByte((byte)options.RenderingPath);
        builder.AppendInt32(options.QualityLevel);
        builder.AppendInt32((int)options.Platform);
        builder.AppendBool(options.IsLwrp);
        builder.AppendInt32(options.SupportedLitShaderMode);

        if (options.HdrpSettings is { } hdrp)
        {
            builder.AppendBool(true);
            builder.AppendBool(hdrp.LightLayers);
            builder.AppendBool(hdrp.Decals);
            builder.AppendInt32(hdrp.DecalBufferCount);
            builder.AppendBool(hdrp.DecalSurfaceGradient);
            builder.AppendBool(hdrp.HighPrecisionDecalNormal);
            builder.AppendBool(hdrp.DecalLayers);
            builder.AppendInt32(BitConverter.SingleToInt32Bits(hdrp.DecalDrawDistance));
            builder.AppendInt32(hdrp.DirectionalShadowResolution0);
            builder.AppendInt32(hdrp.DirectionalShadowResolution1);
            builder.AppendInt32(hdrp.DirectionalShadowResolution2);
            builder.AppendInt32(hdrp.DirectionalShadowResolution3);
            builder.AppendInt32(hdrp.PunctualShadowResolution0);
            builder.AppendInt32(hdrp.PunctualShadowResolution1);
            builder.AppendInt32(hdrp.PunctualShadowResolution2);
            builder.AppendInt32(hdrp.PunctualShadowResolution3);
            builder.AppendInt32(hdrp.HdrpGeneration);
            builder.AppendInt32(hdrp.SubsurfaceSampleBudget);
            builder.AppendInt32(hdrp.SupportedLitShaderMode);
        }
        else
        {
            builder.AppendBool(false);
        }

        if (options.UrpSettings is { } urp)
        {
            builder.AppendBool(true);
            builder.AppendInt32(urp.RenderingMode);
            builder.AppendInt32(urp.DecalTechnique);
            builder.AppendInt32(urp.DBufferSurfaceData);
            builder.AppendBool(urp.DecalLayers);
            builder.AppendInt32(urp.DecalNormalBlend);
            builder.AppendInt32(BitConverter.SingleToInt32Bits(urp.DecalMaxDrawDistance));
            builder.AppendBool(urp.SsaoEnabled);
            builder.AppendInt32(BitConverter.SingleToInt32Bits(urp.SsaoIntensity));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(urp.SsaoRadius));
            builder.AppendInt32(BitConverter.SingleToInt32Bits(urp.SsaoDirectLightingStrength));
            builder.AppendBool(urp.ReflectionProbeBlending);
            builder.AppendBool(urp.ReflectionProbeBoxProjection);
            builder.AppendBool(urp.ReflectionProbeAtlas);
            builder.AppendBool(urp.AccurateGbufferNormals);
            builder.AppendInt32(urp.AdditionalLightsRenderingMode);
            builder.AppendBool(urp.LightLayers);
            builder.AppendBool(urp.RequireDepthTexture);
            builder.AppendBool(urp.RequireOpaqueTexture);
            builder.AppendBool(urp.ScreenSpaceShadowsEnabled);
            builder.AppendBool(urp.SsaoAfterOpaque);
            builder.AppendInt32(urp.SsaoSource);
            builder.AppendBool(urp.SsaoDownsample);
            builder.AppendInt32(urp.SsaoSampleCount);
            builder.AppendInt32(urp.UrpGeneration);
            if (urp.RendererFeatures is { Count: > 0 } rendererFeatures)
            {
                builder.AppendInt32(rendererFeatures.Count);
                for (int i = 0; i < rendererFeatures.Count; i++)
                {
                    var f = rendererFeatures[i];
                    builder.AppendUtf8(f.Name);
                    builder.AppendUtf8(f.ClassName);
                    builder.AppendUtf8(f.AssemblyName);
                    builder.AppendInt32((int)f.Kind);
                    builder.AppendBool(f.IsActive);
                    builder.AppendInt32(f.RenderPassEvent);
                    builder.AppendInt32(f.OrderIndex);
                    builder.AppendInt32((int)f.SupportKind);
                    builder.AppendInt32(unchecked((int)f.LayerMask));
                    builder.AppendInt32(f.RenderQueueType);
                    builder.AppendBool(f.OverrideDepthState);
                    builder.AppendBool(f.WriteDepth);
                    builder.AppendInt32(f.DepthCompareFunction);
                    builder.AppendBool(f.OverrideStencil);
                    builder.AppendInt32(f.StencilRef);
                    builder.AppendInt32(f.FullScreenRequirements);
                    builder.AppendUtf8(f.OverrideMaterial.EffectiveUniqueId);
                    builder.AppendInt32(f.FullScreenPassIndex);
                }
            }
            else
            {
                builder.AppendInt32(0);
            }
        }
        else
        {
            builder.AppendBool(false);
        }

        if (options.ShaderVectors is { Count: > 0 } vectors)
        {
            var sorted = new (string Key, System.Numerics.Vector4 Value)[vectors.Count];
            int idx = 0;
            foreach (var kv in vectors)
            {
                sorted[idx++] = (kv.Key ?? string.Empty, kv.Value);
            }
            Array.Sort(sorted, static (a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));
            builder.AppendInt32(sorted.Length);
            for (int i = 0; i < sorted.Length; i++)
            {
                var v = sorted[i].Value;
                builder.AppendUtf8(sorted[i].Key);
                builder.AppendInt32(BitConverter.SingleToInt32Bits(v.X));
                builder.AppendInt32(BitConverter.SingleToInt32Bits(v.Y));
                builder.AppendInt32(BitConverter.SingleToInt32Bits(v.Z));
                builder.AppendInt32(BitConverter.SingleToInt32Bits(v.W));
            }
        }
        else
        {
            builder.AppendInt32(0);
        }
    }

    private PreparedScene3DShaderMaterial? FinalizePreparedMaterialScene(
        Material material,
        string? shaderLabel,
        int[] unityVersion,
        Func<ShaderPreviewScene> prepareScene,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShaderPreviewService.UsesShaderPreview(unityVersion))
        {
            RecordUnsupportedUnityVersion(material.m_Name, shaderLabel, unityVersion);
            return null;
        }

        long startTicks = Stopwatch.GetTimestamp();
        ShaderPreviewScene prepared;
        try
        {
            prepared = prepareScene();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.MaterialPreparation,
                Stopwatch.GetTimestamp() - startTicks);
            _outcomes.IncrementUnsupportedShader();
            _outcomes.RecordShaderOutcome(material.m_Name, shaderLabel, ShaderPreviewFallbackKind.ApproximatedPbr, ex.Message);
            _outcomes.RecordExecutionMode(ShaderExecutionMode.ApproximateInterpretation);
            _outcomes.RecordVariantDiagnostic(new ShaderVariantDiagnosticReport(
                ShaderName: shaderLabel ?? "<unresolved>",
                SubShaderIndex: -1,
                PassName: string.Empty,
                LightMode: string.Empty,
                ExecutionMode: ShaderExecutionMode.ApproximateInterpretation,
                SourceIrFormat: string.Empty,
                TargetBackend: "Direct3D11",
                MatchedKeywords: Array.Empty<string>(),
                LocalKeywords: Array.Empty<string>(),
                GlobalKeywords: Array.Empty<string>(),
                DroppedKeywords: Array.Empty<string>(),
                ShaderRequirements: 0,
                Platform: string.Empty,
                Incompatibilities:
                [
                    new ShaderVariantIncompatibility(
                        ShaderResourceIncompatibilityKind.MissingShaderVariant,
                        shaderLabel ?? material.m_Name ?? "<unnamed>",
                        Stage: "MaterialPreparation",
                        Detail: $"{ex.GetType().Name}: {ex.Message}")
                ],
                Notes: [ex.Message]));
            throw;
        }
        ShaderArtifactShareHub.Default.Telemetry.RecordStage(
            ShaderPipelineStage.MaterialPreparation,
            Stopwatch.GetTimestamp() - startTicks);

        _outcomes.RecordVariantDiagnostics(prepared.VariantDiagnostics);
        if (!D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared, out string reason))
        {
            _outcomes.IncrementUnsupportedShader();
            _outcomes.RecordShaderOutcome(material.m_Name, prepared.ShaderName, ShaderPreviewFallbackKind.ApproximatedPbr, reason);
            _outcomes.RecordExecutionMode(ShaderExecutionMode.ApproximateInterpretation);
            _outcomes.RecordVariantDiagnostic(new ShaderVariantDiagnosticReport(
                ShaderName: prepared.ShaderName,
                SubShaderIndex: -1,
                PassName: string.Empty,
                LightMode: string.Empty,
                ExecutionMode: ShaderExecutionMode.ApproximateInterpretation,
                SourceIrFormat: string.Empty,
                TargetBackend: "Direct3D11",
                MatchedKeywords: Array.Empty<string>(),
                LocalKeywords: Array.Empty<string>(),
                GlobalKeywords: Array.Empty<string>(),
                DroppedKeywords: Array.Empty<string>(),
                ShaderRequirements: 0,
                Platform: string.Empty,
                Incompatibilities:
                [
                    new ShaderVariantIncompatibility(
                        ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                        prepared.ShaderName,
                        Stage: "SceneRendering",
                        Detail: reason)
                ],
                Notes: [reason]));
            _outcomes.LogWarningOnce(
                prepared.ShaderName,
                reason,
                $"Cannot render shader '{prepared.ShaderName}' on '{material.m_Name}': {reason}.");
            return null;
        }

        string? fallbackReason = prepared.FallbackReason
            ?? (prepared.FallbackNotes.Count > 0 ? string.Join("; ", prepared.FallbackNotes) : null);
        _outcomes.RecordShaderOutcome(material.m_Name, prepared.ShaderName, prepared.FallbackKind, fallbackReason);
        _outcomes.RecordExecutionMode(prepared.ExecutionMode);
        bool requiresFullMeshAttributes = D3D11ShaderPreviewRenderer.SceneRequiresFullMeshAttributes(prepared);
        return new PreparedScene3DShaderMaterial(
            prepared,
            prepared.IsAnimated,
            requiresFullMeshAttributes,
            prepared.FallbackKind,
            prepared.FallbackNotes);
    }

    private void RecordMissingShader(Material material, string reason)
    {
        _outcomes.IncrementMissingShader();
        _outcomes.RecordShaderOutcome(material.m_Name, null, ShaderPreviewFallbackKind.ApproximatedPbr, reason);
        _outcomes.RecordExecutionMode(ShaderExecutionMode.ApproximateInterpretation);
        _outcomes.RecordVariantDiagnostic(new ShaderVariantDiagnosticReport(
            ShaderName: "<unresolved>",
            SubShaderIndex: -1,
            PassName: string.Empty,
            LightMode: string.Empty,
            ExecutionMode: ShaderExecutionMode.ApproximateInterpretation,
            SourceIrFormat: string.Empty,
            TargetBackend: string.Empty,
            MatchedKeywords: Array.Empty<string>(),
            LocalKeywords: Array.Empty<string>(),
            GlobalKeywords: Array.Empty<string>(),
            DroppedKeywords: Array.Empty<string>(),
            ShaderRequirements: 0,
            Platform: string.Empty,
            Incompatibilities:
            [
                new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.MissingShaderVariant,
                    material.m_Name ?? "<unnamed>",
                    Stage: "ShaderLookup",
                    Detail: reason)
            ],
            Notes: [reason]));
        _outcomes.LogWarningOnce(
            Scene3DShaderOutcomeTracker.BuildMaterialWarningKey(material),
            "missing-shader",
            $"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
    }

    private void RecordUnsupportedUnityVersion(string? materialName, string? shaderLabel, int[]? unityVersion)
    {
        _outcomes.IncrementUnsupportedShader();
        string versionText = unityVersion is { Length: > 0 }
            ? string.Join(".", unityVersion)
            : "<unknown>";
        string reason = $"Unity {versionText} shaders are not natively compiled; using PBR approximation.";
        _outcomes.RecordShaderOutcome(
            materialName,
            shaderLabel,
            ShaderPreviewFallbackKind.ApproximatedPbr,
            reason);
        _outcomes.RecordExecutionMode(ShaderExecutionMode.ApproximateInterpretation);
        _outcomes.RecordVariantDiagnostic(new ShaderVariantDiagnosticReport(
            ShaderName: shaderLabel ?? "<unresolved>",
            SubShaderIndex: -1,
            PassName: string.Empty,
            LightMode: string.Empty,
            ExecutionMode: ShaderExecutionMode.ApproximateInterpretation,
            SourceIrFormat: string.Empty,
            TargetBackend: string.Empty,
            MatchedKeywords: Array.Empty<string>(),
            LocalKeywords: Array.Empty<string>(),
            GlobalKeywords: Array.Empty<string>(),
            DroppedKeywords: Array.Empty<string>(),
            ShaderRequirements: 0,
            Platform: string.Empty,
            Incompatibilities:
            [
                new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.UnsupportedShaderModel,
                    shaderLabel ?? materialName ?? "<unnamed>",
                    Stage: "VersionCheck",
                    Detail: reason)
            ],
            Notes: [reason]));
        _outcomes.LogWarningOnce(
            versionText,
            "unsupported-unity-version",
            $"Real shader view: Unity {versionText} shaders are not supported yet.");
    }
}
