#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class Scene3DMaterialPreparer
{
    private sealed class ShaderAssetNotFoundException : Exception;

    private delegate ShaderPreviewScene AuxiliaryPrepareDelegate(
        Shader shader,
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
        AuxiliaryPrepareDelegate Prepare);

    private static readonly AuxiliaryMaterialSpec SkyboxSpec = new(
        DisplayLabel: "skybox",
        UnavailableReason: "skybox-unavailable",
        UnsupportedReason: "skybox-unsupported",
        AllowMainFallback: false,
        Prepare: static (shader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareSkyboxForScene3D(shader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts));

    private static readonly AuxiliaryMaterialSpec UrpDecalSpec = new(
        DisplayLabel: "URP DecalProjector",
        UnavailableReason: "urp-decal-projector-unavailable",
        UnsupportedReason: "urp-decal-projector-unsupported",
        AllowMainFallback: true,
        Prepare: static (shader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareUrpDecalProjectorForScene3D(shader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts));

    private static readonly AuxiliaryMaterialSpec HdrpDecalSpec = new(
        DisplayLabel: "HDRP DecalProjector",
        UnavailableReason: "decal-projector-unavailable",
        UnsupportedReason: "decal-projector-unsupported",
        AllowMainFallback: true,
        Prepare: static (shader, material, loadExt, resolve, cache, ct, opts) =>
            ShaderPreviewService.PrepareHdrpDecalProjectorForScene3D(shader, material, loadExt, resolve, ct, cache: cache, sceneOptions: opts));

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
        Dictionary<int, Scene3DLightmapEntry>? lightmapByIndex)
    {
        bool inferHdrpLightmap = options == null || ReferenceEquals(options, Scene3DShaderPrepareOptions.Default);
        options = Scene3DShaderPrepareOptions.ForEnvironment(options, snapshot.Environment);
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
        Scene3DShaderPrepareOptions? options)
    {
        bool inferHdrpLightmap = options == null || ReferenceEquals(options, Scene3DShaderPrepareOptions.Default);
        options = Scene3DShaderPrepareOptions.ForEnvironment(options, snapshot.Environment);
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
        Scene3DShaderPrepareOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(cache);
        cancellationToken.ThrowIfCancellationRequested();

        options = ResolveSingleEffectiveOptions(snapshot, item, options);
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
        Scene3DShaderPrepareOptions? options)
    {
        bool materialLocated = false;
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

            var mainMaterial = EphemeralObjectMaterializer.TryGetObjectReadOnly<Material>(
                _mainAssetsManager,
                effectiveFileName,
                materialRef.PathId,
                ClassIDType.Material,
                indexedOriginalPath);
            if (mainMaterial != null
                && (mainMaterial.m_Parent == null || mainMaterial.m_Parent.IsNull)
                && mainMaterial.m_Shader != null
                && !mainMaterial.m_Shader.IsNull
                && mainMaterial.assetsFile != null
                && _materializer.TryResolveShaderInMainReadOnly(mainMaterial, out var mainShader)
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

        var shader = _materializer.ResolvePPtrEphemerally<Shader>(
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

    private PreparedScene3DShaderMaterial? TryPrepareMaterialByRef(
        string? materialFileName,
        long materialPathId,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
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

        // Fast path: check read-only if material and all referenced shaders/textures are already resolvable in main.
        var mainMaterial = EphemeralObjectMaterializer.TryGetObjectReadOnly<Material>(
            _mainAssetsManager,
            effectiveFileName,
            materialPathId,
            ClassIDType.Material,
            indexedOriginalPath);
        if (mainMaterial != null)
        {
            if (TryResolveMaterialInMainManagerReadOnly(mainMaterial, cache, cancellationToken, options, out var preparedFromMain))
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
            preferredDiskPath: indexedOriginalPath);
        if (ephemeralMaterial != null)
        {
            materialLocated = true;
            return PrepareMaterialInEphemeralManager(ephemeralMaterial, cache, cancellationToken, options);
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
        out bool materialLocated)
    {
        cancellationToken.ThrowIfCancellationRequested();
        materialLocated = false;
        if (gameObjectPathId == 0)
        {
            return null;
        }

        // Try read-only from main AssetsManager first (materializing only the single GameObject and its Renderer).
        var mainGo = EphemeralObjectMaterializer.TryGetObjectReadOnly<GameObject>(
            _mainAssetsManager,
            sourceFileName,
            gameObjectPathId,
            ClassIDType.GameObject);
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
                out materialLocated,
                reference.AssetUniqueId);
        }

        // Otherwise load just the GameObject and its single Renderer component ephemerally from disk.
        var ephemeralGo = _materializer.TryLoadObjectEphemerally<GameObject>(
            sourceFileName,
            gameObjectPathId,
            ClassIDType.GameObject,
            cancellationToken);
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
        return PrepareMaterialInEphemeralManager(ephemeralMaterial, cache, cancellationToken, options);
    }

    private bool TryResolveMaterialInMainManagerReadOnly(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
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

        if (!_materializer.TryResolveShaderInMainReadOnly(material, out var shader) || shader == null)
        {
            return false;
        }

        if (!Scene3DDependencyPreloader.AreAllExternalAssetsResolvableInMain(_mainAssetsManager, material, shader))
        {
            return false;
        }

        result = PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: _materializer.ResolveHandleReadOnlyFromMain,
            cache,
            cancellationToken,
            options);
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
        Scene3DShaderPrepareOptions? options)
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
                cancellationToken);
        }

        if (material.m_Shader == null || material.m_Shader.IsNull)
        {
            RecordMissingShader(material, "Material has an empty shader reference; falling back to PBR approximation.");
            return null;
        }

        // Fast path: resolve target SerializedFile + PathID and check/populate ShaderPreviewSceneCache
        // with single-flight deduplication before deserializing a multi-megabyte Shader blob from disk.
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
                var readerKey = new ShaderPreviewSceneCache.ReaderCacheKey(fileKey, material.m_Shader.m_PathID);
                ShaderPreviewReader? cachedReader = null;
                bool missingShaderAsset = false;
                try
                {
                    cachedReader = cache.GetOrAddReader(readerKey, () =>
                    {
                        var loadedShader = _materializer.MaterializeFromEphemeralFile<Shader>(
                            shaderTargetFile,
                            material.m_Shader.m_PathID,
                            cacheInFile: false);
                        if (loadedShader == null)
                        {
                            throw new ShaderAssetNotFoundException();
                        }
                        _outcomes.IncrementShaderDiskDecode();
                        return ShaderPreviewSceneCache.ReadForPreview(loadedShader);
                    });
                }
                catch (ShaderAssetNotFoundException)
                {
                    missingShaderAsset = true;
                }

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
                    return PrepareMaterialCoreWithReader(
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

        return PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: _materializer.ResolveHandleEphemerally,
            cache,
            cancellationToken,
            options);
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

        ShaderPreviewScene prepared;
        try
        {
            prepared = prepareScene();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            _outcomes.IncrementUnsupportedShader();
            _outcomes.RecordShaderOutcome(material.m_Name, shaderLabel, ShaderPreviewFallbackKind.ApproximatedPbr, ex.Message);
            throw;
        }

        if (!D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared, out string reason))
        {
            _outcomes.IncrementUnsupportedShader();
            _outcomes.RecordShaderOutcome(material.m_Name, prepared.ShaderName, ShaderPreviewFallbackKind.ApproximatedPbr, reason);
            _outcomes.LogWarningOnce(
                prepared.ShaderName,
                reason,
                $"Cannot render shader '{prepared.ShaderName}' on '{material.m_Name}': {reason}.");
            return null;
        }

        string? fallbackReason = prepared.FallbackNotes.Count > 0 ? string.Join("; ", prepared.FallbackNotes) : null;
        _outcomes.RecordShaderOutcome(material.m_Name, prepared.ShaderName, prepared.FallbackKind, fallbackReason);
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
        _outcomes.RecordShaderOutcome(
            materialName,
            shaderLabel,
            ShaderPreviewFallbackKind.ApproximatedPbr,
            $"Unity {versionText} shaders are not natively compiled; using PBR approximation.");
        _outcomes.LogWarningOnce(
            versionText,
            "unsupported-unity-version",
            $"Real shader view: Unity {versionText} shaders are not supported yet.");
    }
}
