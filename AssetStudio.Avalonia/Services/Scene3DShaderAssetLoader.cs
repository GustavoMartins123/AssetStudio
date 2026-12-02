#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed record PreparedScene3DShaderMaterial(ShaderPreviewScene Scene, bool IsAnimated);

internal sealed record PreparedScene3DShaderMesh(ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices);

/// <summary>
/// Thread-safe, wave-scoped read-only asset loader for Scene 3D real shaders.
/// Resolves materials, shaders, external textures, and meshes either read-only from already-loaded
/// files in the main <see cref="AssetsManager"/> or from a disposable wave-local ephemeral
/// <see cref="AssetsManager"/> using lazy <see cref="UnityFsBlockStream"/> decompression.
/// Never mutates the main <see cref="AssetsManager"/> collections, never retains bundles, and never
/// triggers UI asset-list callbacks.
/// </summary>
internal sealed class Scene3DShaderAssetSession : IDisposable
{
    private readonly AssetsManager _mainAssetsManager;
    private readonly Func<string, string?> _resolveDiskPathByFileName;
    private readonly object _ephemeralLock = new();
    private readonly HashSet<string> _openedDiskPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadedDirectExternals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ManualResetEventSlim> _inFlightDirectExternals = new(StringComparer.OrdinalIgnoreCase);
    private AssetsManager? _ephemeralManager;
    private bool _disposed;

    public Scene3DShaderAssetSession(
        AssetsManager mainAssetsManager,
        Func<string, string?> resolveDiskPathByFileName)
    {
        ArgumentNullException.ThrowIfNull(mainAssetsManager);
        ArgumentNullException.ThrowIfNull(resolveDiskPathByFileName);
        _mainAssetsManager = mainAssetsManager;
        _resolveDiskPathByFileName = resolveDiskPathByFileName;
    }

    public PreparedScene3DShaderMaterial? TryPrepareMaterial(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(cache);
        cancellationToken.ThrowIfCancellationRequested();

        if (item.MaterialPathId != 0)
        {
            return TryPrepareMaterialByRef(item.MaterialSourceFileName, item.MaterialPathId, item.Name, cache, cancellationToken);
        }

        if (item.GameObjectPathId == 0)
        {
            return null;
        }

        int slot = (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
            ? Math.Max(0, snapshot.UniqueMeshes[item.MeshIndex].FirstSubMesh)
            : 0;

        return TryPrepareMaterialFromGameObject(item.SourceFileName, item.GameObjectPathId, slot, item.Name, cache, cancellationToken);
    }

    public PreparedScene3DShaderMesh? TryPrepareMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Scene3DMeshGeometryPayload? capturedFallbackPayload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count)
        {
            return null;
        }

        var unique = snapshot.UniqueMeshes[meshIndex];
        Mesh? mesh = unique.SourceMesh;

        if (mesh == null && unique.MeshPathId != 0)
        {
            mesh = TryGetObjectReadOnly<Mesh>(_mainAssetsManager, unique.MeshSourceFileName, unique.MeshPathId);
            if (mesh == null)
            {
                mesh = TryLoadObjectEphemerally<Mesh>(unique.MeshSourceFileName, unique.MeshPathId, cancellationToken);
            }
        }

        if (mesh != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (vertices, indices) = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(
                mesh,
                unique.FirstSubMesh,
                unique.SubMeshCount);
            return new PreparedScene3DShaderMesh(vertices, indices);
        }

        var payload = capturedFallbackPayload ?? unique.PreparedGeometry;
        if (payload != null && payload.IsValid)
        {
            return ConvertPayloadToVertices(payload);
        }

        return null;
    }

    public static PreparedScene3DShaderMesh ConvertPayloadToVertices(Scene3DMeshGeometryPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return ConvertInterleavedToVertices(payload.InterleavedPosNormUv, payload.Indices);
    }

    public static PreparedScene3DShaderMesh BuildAnimatedMeshVertices(Scene3DAnimatedMeshFrame frame)
    {
        if (frame.SourceMesh != null && frame.UnityPositions != null)
        {
            var (vertices, indices) = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(
                frame.SourceMesh,
                frame.FirstSubMesh,
                frame.SubMeshCount,
                frame.UnityPositions,
                frame.UnityNormals);
            return new PreparedScene3DShaderMesh(vertices, indices);
        }

        return ConvertInterleavedToVertices(frame.Vertices, frame.Indices);
    }

    public static PreparedScene3DShaderMesh ConvertInterleavedToVertices(float[] interleavedRightHanded, int[] indicesRightHanded)
    {
        ArgumentNullException.ThrowIfNull(interleavedRightHanded);
        ArgumentNullException.ThrowIfNull(indicesRightHanded);

        int vertexCount = interleavedRightHanded.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
        var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];
        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
            vertices[v] = new ShaderPreviewRenderer.Vertex(
                new NumericsVector4(-interleavedRightHanded[o], interleavedRightHanded[o + 1], interleavedRightHanded[o + 2], 1f),
                new NumericsVector4(-interleavedRightHanded[o + 3], interleavedRightHanded[o + 4], interleavedRightHanded[o + 5], 0f),
                new NumericsVector4(1f, 0f, 0f, 1f),
                NumericsVector4.One,
                new NumericsVector4(interleavedRightHanded[o + 6], interleavedRightHanded[o + 7], 0f, 0f),
                BlendWeights: NumericsVector4.UnitX);
        }

        var indices = D3D11ShaderPreviewRenderer.ConvertSceneIndices(indicesRightHanded);
        if (vertices.Length == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        return new PreparedScene3DShaderMesh(vertices, indices);
    }

    private PreparedScene3DShaderMaterial? TryPrepareMaterialByRef(
        string? materialFileName,
        long materialPathId,
        string itemName,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Fast path: check read-only if material AND its referenced externals are already in memory.
        var mainMaterial = TryGetObjectReadOnly<Material>(_mainAssetsManager, materialFileName, materialPathId);
        if (mainMaterial != null)
        {
            if (TryResolveMaterialInMainManagerReadOnly(mainMaterial, cache, cancellationToken, out var preparedFromMain))
            {
                return preparedFromMain;
            }
        }

        // Ephemeral disk path: open only the material file and its directly referenced shader/texture bundles.
        var ephemeralMaterial = TryLoadObjectEphemerally<Material>(materialFileName, materialPathId, cancellationToken);
        if (ephemeralMaterial != null)
        {
            return PrepareMaterialInEphemeralManager(ephemeralMaterial, cache, cancellationToken);
        }

        // Final fallback for pure in-memory SerializedFiles (no disk path) where partial externals may exist in main.
        if (mainMaterial != null)
        {
            return PrepareMaterialFromMainFallback(mainMaterial, cache, cancellationToken);
        }

        Logger.Warning($"Real shader view: material of '{itemName}' could not be loaded.");
        return null;
    }

    private PreparedScene3DShaderMaterial? TryPrepareMaterialFromGameObject(
        string? sourceFileName,
        long gameObjectPathId,
        int materialSlot,
        string itemName,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Try read-only from main AssetsManager first (materializing only the single GameObject + its Renderer).
        var mainGo = TryGetObjectReadOnly<GameObject>(_mainAssetsManager, sourceFileName, gameObjectPathId);
        if (mainGo != null && TryExtractRendererMaterialRef(mainGo, materialSlot, out var mainMatRef))
        {
            if (TryResolveMaterialRefFromSerializedFile(mainGo.assetsFile, mainMatRef, out string? matFile, out long matPathId))
            {
                return TryPrepareMaterialByRef(matFile, matPathId, itemName, cache, cancellationToken);
            }
        }

        // Otherwise load just the GameObject + its single Renderer component ephemerally from disk.
        var ephemeralGo = TryLoadObjectEphemerally<GameObject>(sourceFileName, gameObjectPathId, cancellationToken);
        if (ephemeralGo == null || !TryExtractRendererMaterialRef(ephemeralGo, materialSlot, out var ephemeralMatRef))
        {
            Logger.Warning($"Real shader view: material of '{itemName}' could not be loaded.");
            return null;
        }

        if (ephemeralMatRef.m_FileID > 0)
        {
            EnsureSpecificExternalLoadedInEphemeral(ephemeralGo.assetsFile, ephemeralMatRef.m_FileID, cancellationToken);
        }

        var ephemeralMaterial = ResolvePPtrEphemerally<Material>(ephemeralGo.assetsFile, ephemeralMatRef, cancellationToken);
        if (ephemeralMaterial == null)
        {
            Logger.Warning($"Real shader view: material of '{itemName}' could not be loaded.");
            return null;
        }

        return PrepareMaterialInEphemeralManager(ephemeralMaterial, cache, cancellationToken);
    }

    private bool TryResolveMaterialInMainManagerReadOnly(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        out PreparedScene3DShaderMaterial? result)
    {
        result = null;
        if (material.m_Shader == null || material.m_Shader.IsNull || material.assetsFile == null)
        {
            return false;
        }

        if (!TryResolveShaderInMainReadOnly(material, out var shader) || shader == null)
        {
            return false;
        }

        // Verify all non-null material textures and shader dependencies have their target files already loaded in main.
        if (!AreAllExternalFilesLoadedInManager(material, shader))
        {
            return false;
        }

        result = PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: ResolveHandleReadOnlyFromMain,
            cache,
            cancellationToken);
        return true;
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialFromMainFallback(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken)
    {
        if (!TryResolveShaderInMainReadOnly(material, out var shader) || shader == null)
        {
            Logger.Warning($"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
            return null;
        }

        return PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: ResolveHandleReadOnlyFromMain,
            cache,
            cancellationToken);
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialInEphemeralManager(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (material.m_Shader == null || material.m_Shader.IsNull || material.assetsFile == null)
        {
            Logger.Warning($"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
            return null;
        }

        if (material.m_Shader.m_FileID > 0)
        {
            EnsureSpecificExternalLoadedInEphemeral(material.assetsFile, material.m_Shader.m_FileID, cancellationToken);
        }

        var shader = ResolvePPtrEphemerally<Shader>(material.assetsFile, material.m_Shader, cancellationToken);
        if (shader == null)
        {
            Logger.Warning($"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
            return null;
        }

        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            Logger.Warning($"Real shader view: Unity {string.Join(".", shader.version)} shaders are not supported yet.");
            return null;
        }

        // Pre-open ONLY the specific external files referenced by this material's texture slots and shader dependencies.
        PreloadReferencedExternalsInEphemeral(material, shader, cancellationToken);

        return PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: EnsureDirectEphemeralExternalsLoaded,
            resolveAsset: ResolveHandleEphemerally,
            cache,
            cancellationToken);
    }

    private static PreparedScene3DShaderMaterial? PrepareMaterialCore(
        Shader shader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            Logger.Warning($"Real shader view: Unity {string.Join(".", shader.version)} shaders are not supported yet.");
            return null;
        }

        var prepared = ShaderPreviewService.PrepareForScene3D(
            shader,
            material,
            loadExternalSources,
            resolveAsset,
            cancellationToken,
            cache: cache);
        if (!D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared, out string reason))
        {
            Logger.Warning($"Real shader view: '{prepared.ShaderName}' on '{material.m_Name}' stays approximate because {reason}.");
            return null;
        }

        return new PreparedScene3DShaderMaterial(prepared, prepared.IsAnimated);
    }

    private bool TryResolveShaderInMainReadOnly(Material material, out Shader? shader)
    {
        shader = null;
        if (material.m_Shader == null || material.m_Shader.IsNull || material.assetsFile == null)
        {
            return false;
        }

        if (!material.m_Shader.TryGetAssetsFile(out var shaderFile) || shaderFile == null)
        {
            return false;
        }

        shader = TryMaterializeFromSerializedFileReadOnly<Shader>(shaderFile, material.m_Shader.m_PathID);
        return shader != null;
    }

    private static bool AreAllExternalFilesLoadedInManager(Material material, Shader shader)
    {
        if (material.m_SavedProperties?.m_TexEnvs is { } texEnvs)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var texPtr = texEnvs[i].Value?.m_Texture;
                if (texPtr == null || texPtr.IsNull || texPtr.m_FileID == 0)
                {
                    continue;
                }

                if (!texPtr.TryGetAssetsFile(out _))
                {
                    return false;
                }
            }
        }

        if (shader.m_Dependencies is { Length: > 0 } deps)
        {
            for (int i = 0; i < deps.Length; i++)
            {
                var dep = deps[i];
                if (dep == null || dep.IsNull || dep.m_FileID == 0)
                {
                    continue;
                }

                if (!dep.TryGetAssetsFile(out _))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void PreloadReferencedExternalsInEphemeral(Material material, Shader shader, CancellationToken cancellationToken)
    {
        if (material.assetsFile != null && material.m_SavedProperties?.m_TexEnvs is { } texEnvs)
        {
            var openedFileIds = new HashSet<int>();
            for (int i = 0; i < texEnvs.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var texPtr = texEnvs[i].Value?.m_Texture;
                if (texPtr != null && !texPtr.IsNull && texPtr.m_FileID > 0 && openedFileIds.Add(texPtr.m_FileID))
                {
                    EnsureSpecificExternalLoadedInEphemeral(material.assetsFile, texPtr.m_FileID, cancellationToken);
                }
            }
        }

        if (shader.assetsFile != null && shader.m_Dependencies is { Length: > 0 } deps)
        {
            var openedFileIds = new HashSet<int>();
            for (int i = 0; i < deps.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dep = deps[i];
                if (dep != null && !dep.IsNull && dep.m_FileID > 0 && openedFileIds.Add(dep.m_FileID))
                {
                    EnsureSpecificExternalLoadedInEphemeral(shader.assetsFile, dep.m_FileID, cancellationToken);
                }
            }
        }
    }

    private bool TryExtractRendererMaterialRef(GameObject go, int materialSlot, out PPtr<Material> materialRef)
    {
        materialRef = null!;
        var sf = go.assetsFile;
        if (sf == null || go.m_Components == null || go.m_Components.Length == 0)
        {
            return false;
        }

        Renderer? renderer = (Renderer?)go.m_MeshRenderer ?? go.m_SkinnedMeshRenderer;
        if (renderer == null)
        {
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var compPtr = go.m_Components[i];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                SerializedFile? compFile = compPtr.m_FileID == 0
                    ? sf
                    : (compPtr.TryGetAssetsFile(out var extFile) ? extFile : null);
                if (compFile == null || compFile.ObjectInfoDic == null)
                {
                    continue;
                }

                if (!compFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var info) || info == null)
                {
                    continue;
                }

                if (info.classID != (int)ClassIDType.MeshRenderer && info.classID != (int)ClassIDType.SkinnedMeshRenderer)
                {
                    continue;
                }

                renderer = TryMaterializeFromSerializedFileReadOnly<Renderer>(compFile, compPtr.m_PathID);
                if (renderer != null)
                {
                    break;
                }
            }
        }

        var materials = renderer?.m_Materials;
        if (materials == null || materials.Length == 0)
        {
            return false;
        }

        var selected = materials[Math.Min(Math.Max(0, materialSlot), materials.Length - 1)];
        if (selected == null || selected.IsNull)
        {
            return false;
        }

        materialRef = selected;
        return true;
    }

    private static bool TryResolveMaterialRefFromSerializedFile(
        SerializedFile? sourceFile,
        PPtr<Material> matRef,
        out string? fileName,
        out long pathId)
    {
        fileName = null;
        pathId = 0;
        if (sourceFile == null || matRef.IsNull)
        {
            return false;
        }

        pathId = matRef.m_PathID;
        if (matRef.m_FileID == 0)
        {
            fileName = sourceFile.fileName;
            return !string.IsNullOrWhiteSpace(fileName);
        }

        if (sourceFile.m_Externals != null && matRef.m_FileID > 0 && matRef.m_FileID <= sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[matRef.m_FileID - 1];
            fileName = !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : Path.GetFileName(ext.pathName);
            return !string.IsNullOrWhiteSpace(fileName);
        }

        return false;
    }

    private AssetStudio.Object? ResolveHandleReadOnlyFromMain(AssetHandle handle)
    {
        if (handle == null)
        {
            return null;
        }

        if (handle.RealObject != null)
        {
            return handle.RealObject;
        }

        var sf = handle.SourceFile;
        if (sf == null && !string.IsNullOrWhiteSpace(handle.SerializedFileName))
        {
            _mainAssetsManager.TryFindSerializedFile(handle.SerializedFileName, handle.OriginalPath, out sf);
        }

        if (sf == null)
        {
            return null;
        }

        return TryMaterializeFromSerializedFileReadOnly<AssetStudio.Object>(sf, handle.PathID);
    }

    private AssetStudio.Object? ResolveHandleEphemerally(AssetHandle handle)
    {
        if (handle == null || _disposed)
        {
            return null;
        }

        if (handle.RealObject != null)
        {
            return handle.RealObject;
        }

        var sf = handle.SourceFile;
        if (sf == null)
        {
            return null;
        }

        return MaterializeFromEphemeralFile<AssetStudio.Object>(sf, handle.PathID, cacheInFile: true);
    }

    private T? ResolvePPtrEphemerally<T>(SerializedFile sourceFile, PPtr<T> reference, CancellationToken cancellationToken)
        where T : AssetStudio.Object
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.IsNull)
        {
            return null;
        }

        reference.ResetCache();
        if (!reference.TryGetAssetsFile(out var target) || target == null)
        {
            EnsureDirectEphemeralExternalsLoaded(sourceFile, cancellationToken);
            reference.ResetCache();
            if (!reference.TryGetAssetsFile(out target) || target == null)
            {
                return null;
            }
        }

        return MaterializeFromEphemeralFile<T>(target, reference.m_PathID, cacheInFile: true);
    }

    private T? TryLoadObjectEphemerally<T>(string? serializedFileName, long pathId, CancellationToken cancellationToken)
        where T : AssetStudio.Object
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || string.IsNullOrWhiteSpace(serializedFileName) || pathId == 0)
        {
            return null;
        }

        var ephemeral = GetOrCreateEphemeralManager();
        if (!ephemeral.TryFindSerializedFile(serializedFileName, null, out var sf) || sf == null)
        {
            string? diskPath = ResolveDiskPathForSerializedFileName(serializedFileName);
            if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
            {
                return null;
            }

            EnsureDiskFileLoadedInEphemeral(diskPath, cancellationToken);
            ephemeral.TryFindSerializedFile(serializedFileName, diskPath, out sf);
        }

        if (sf == null)
        {
            return null;
        }

        bool cacheInFile = typeof(T) != typeof(Mesh);
        return MaterializeFromEphemeralFile<T>(sf, pathId, cacheInFile);
    }

    private void EnsureSpecificExternalLoadedInEphemeral(SerializedFile sourceFile, int fileId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || sourceFile.m_Externals == null || fileId <= 0 || fileId > sourceFile.m_Externals.Count)
        {
            return;
        }

        var external = sourceFile.m_Externals[fileId - 1];
        EnsureExternalIdentifierLoadedInEphemeral(external, sourceFile.originalPath, cancellationToken);
    }

    private void EnsureDirectEphemeralExternalsLoaded(SerializedFile sourceFile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || sourceFile == null || sourceFile.m_Externals == null || sourceFile.m_Externals.Count == 0)
        {
            return;
        }

        string fileKey = !string.IsNullOrWhiteSpace(sourceFile.originalPath)
            ? $"{sourceFile.originalPath}|{sourceFile.fileName}"
            : sourceFile.fileName ?? string.Empty;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManualResetEventSlim? waitGate = null;
            ManualResetEventSlim? ownedGate = null;

            lock (_ephemeralLock)
            {
                if (_disposed || _loadedDirectExternals.Contains(fileKey))
                {
                    return;
                }

                if (!_inFlightDirectExternals.TryGetValue(fileKey, out waitGate))
                {
                    ownedGate = new ManualResetEventSlim(false);
                    _inFlightDirectExternals[fileKey] = ownedGate;
                }
            }

            if (waitGate != null)
            {
                waitGate.Wait(cancellationToken);
                continue;
            }

            bool completed = false;
            try
            {
                for (int i = 0; i < sourceFile.m_Externals.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureExternalIdentifierLoadedInEphemeral(sourceFile.m_Externals[i], sourceFile.originalPath, cancellationToken);
                }

                completed = true;
                return;
            }
            finally
            {
                lock (_ephemeralLock)
                {
                    if (completed && !_disposed)
                    {
                        _loadedDirectExternals.Add(fileKey);
                    }

                    _inFlightDirectExternals.Remove(fileKey);
                    ownedGate!.Set();
                }
            }
        }
    }

    private void EnsureExternalIdentifierLoadedInEphemeral(
        FileIdentifier? external,
        string? referrerOriginalPath,
        CancellationToken cancellationToken)
    {
        if (external == null || (string.IsNullOrWhiteSpace(external.fileName) && string.IsNullOrWhiteSpace(external.pathName)))
        {
            return;
        }

        var ephemeral = GetOrCreateEphemeralManager();
        if (TryFindExternalInManager(ephemeral, external, out _))
        {
            return;
        }

        string? diskPath = ResolveExternalDiskPath(external, referrerOriginalPath);
        if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
        {
            EnsureDiskFileLoadedInEphemeral(diskPath, cancellationToken);
        }
    }

    private string? ResolveDiskPathForSerializedFileName(string serializedFileName)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        if (_mainAssetsManager.TryFindSerializedFile(serializedFileName, null, out var mainSf)
            && mainSf != null
            && !string.IsNullOrWhiteSpace(mainSf.originalPath)
            && File.Exists(mainSf.originalPath))
        {
            return mainSf.originalPath;
        }

        return _resolveDiskPathByFileName(serializedFileName);
    }

    private string? ResolveExternalDiskPath(FileIdentifier external, string? referrerOriginalPath)
    {
        string? referrerDir = !string.IsNullOrWhiteSpace(referrerOriginalPath)
            ? Path.GetDirectoryName(referrerOriginalPath)
            : null;

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCandidateNames(candidates, external.fileName);
        AddCandidateNames(candidates, external.pathName);

        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(referrerDir))
            {
                string sibling = Path.Combine(referrerDir, candidate);
                if (File.Exists(sibling))
                {
                    return sibling;
                }
            }

            if (_mainAssetsManager.TryFindSerializedFile(candidate, null, out var mainSf)
                && mainSf != null
                && !string.IsNullOrWhiteSpace(mainSf.originalPath)
                && File.Exists(mainSf.originalPath))
            {
                return mainSf.originalPath;
            }

            string? resolved = _resolveDiskPathByFileName(candidate);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        return null;
    }

    private static void AddCandidateNames(HashSet<string> candidates, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        string normalized = raw.Trim().Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["archive:/".Length..];
        }

        candidates.Add(normalized);
        int lastSlash = normalized.LastIndexOf('/');
        if (lastSlash >= 0 && lastSlash + 1 < normalized.Length)
        {
            candidates.Add(normalized[(lastSlash + 1)..]);
        }
    }

    private static bool TryFindExternalInManager(AssetsManager manager, FileIdentifier external, out SerializedFile? found)
    {
        found = null;
        if (!string.IsNullOrWhiteSpace(external.fileName))
        {
            if (manager.TryFindSerializedFile(external.fileName, null, out var byName) && byName != null)
            {
                found = byName;
                return true;
            }
            if (manager.TryFindSerializedFile(external.fileName, external.pathName, out var byNameAndPath) && byNameAndPath != null)
            {
                found = byNameAndPath;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(external.pathName))
        {
            string fileName = Path.GetFileName(external.pathName.Replace('\\', '/'));
            if (!string.IsNullOrWhiteSpace(fileName)
                && manager.TryFindSerializedFile(fileName, external.pathName, out var byPath)
                && byPath != null)
            {
                found = byPath;
                return true;
            }
        }

        return false;
    }

    private AssetsManager GetOrCreateEphemeralManager()
    {
        var existing = Volatile.Read(ref _ephemeralManager);
        if (existing != null)
        {
            return existing;
        }

        lock (_ephemeralLock)
        {
            if (_ephemeralManager == null)
            {
                _ephemeralManager = new AssetsManager
                {
                    LazyLoading = true,
                    AutoLoadExternalDependencies = false,
                    AutoLoadCatalogDependencies = false,
                    ProjectRoot = _mainAssetsManager.ProjectRoot,
                    SpecifyUnityVersion = _mainAssetsManager.SpecifyUnityVersion
                };
            }

            return _ephemeralManager;
        }
    }

    private void EnsureDiskFileLoadedInEphemeral(string diskPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = Path.GetFullPath(diskPath);

        lock (_ephemeralLock)
        {
            if (_disposed || !_openedDiskPaths.Add(fullPath))
            {
                return;
            }

            var ephemeral = GetOrCreateEphemeralManager();
            var addedFiles = new List<SerializedFile>(2);
            try
            {
                if (fullPath.EndsWith(".split0", StringComparison.OrdinalIgnoreCase))
                {
                    int before = ephemeral.assetsFileList.Count;
                    ephemeral.LoadFilesForPreview(fullPath);
                    CollectNewFilesLocked(ephemeral, before, addedFiles);
                }
                else
                {
                    var reader = new FileReader(fullPath);
                    switch (reader.FileType)
                    {
                        case FileType.BundleFile:
                            try
                            {
                                LoadBundleIntoEphemeralLocked(reader, fullPath, ephemeral, addedFiles);
                            }
                            finally
                            {
                                reader.Dispose();
                            }
                            break;

                        case FileType.AssetsFile:
                            try
                            {
                                var sf = new SerializedFile(reader, ephemeral);
                                sf.originalPath = fullPath;
                                ApplyVersionAndTypeTrees(sf, bundleUnityRevision: null);
                                AddSerializedFileLocked(ephemeral, sf, addedFiles);
                            }
                            catch
                            {
                                reader.Dispose();
                                throw;
                            }
                            break;

                        case FileType.WebFile:
                        case FileType.GZipFile:
                        case FileType.BrotliFile:
                        case FileType.ZipFile:
                            reader.Dispose();
                            int before = ephemeral.assetsFileList.Count;
                            ephemeral.LoadFilesForPreview(fullPath);
                            CollectNewFilesLocked(ephemeral, before, addedFiles);
                            break;

                        default:
                            reader.Dispose();
                            break;
                    }
                }

                for (int i = 0; i < addedFiles.Count; i++)
                {
                    IndexRelevantObjectsForShaderResolution(ephemeral, addedFiles[i]);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Real shader ephemeral open failed for '{Path.GetFileName(fullPath)}': {ex.Message}");
            }
        }
    }

    private void LoadBundleIntoEphemeralLocked(
        FileReader reader,
        string originalPath,
        AssetsManager ephemeral,
        List<SerializedFile> addedFiles)
    {
        var bundleFile = new BundleFile(
            reader,
            decompressionCache: null,
            allowParallelDecompression: false,
            lowMemoryThresholdOverride: Scene3DEphemeralBundleReader.DefaultNonLazyLowMemoryThresholdBytes,
            serializedFilesOnly: false,
            lazyBlockDecompression: true);

        if (TypeTreeStore.IsTypeTreeArchive(bundleFile))
        {
            bundleFile.Dispose();
            return;
        }

        if (bundleFile.BlocksStream != null)
        {
            ephemeral.bundleStreams.Add(bundleFile.BlocksStream);
        }

        string baseDir = Path.GetDirectoryName(originalPath) ?? string.Empty;
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < bundleFile.fileList.Length; i++)
        {
            var entry = bundleFile.fileList[i];
            if (entry == null)
            {
                continue;
            }

            string dummyPath = BuildSafeEntryPath(baseDir, entry.path);
            FileReader subReader;
            try
            {
                subReader = new FileReader(dummyPath, entry.stream);
            }
            catch
            {
                entry.stream.Dispose();
                continue;
            }

            if (subReader.FileType == FileType.AssetsFile)
            {
                if (!seenFileNames.Add(subReader.FileName))
                {
                    subReader.Dispose();
                    continue;
                }

                try
                {
                    var sf = new SerializedFile(subReader, ephemeral);
                    sf.originalPath = originalPath;
                    ApplyVersionAndTypeTrees(sf, bundleFile.m_Header.unityRevision);
                    AddSerializedFileLocked(ephemeral, sf, addedFiles);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Real shader ephemeral bundle skipped entry '{entry.fileName}' in '{Path.GetFileName(originalPath)}': {ex.Message}");
                    subReader.Dispose();
                }
            }
            else
            {
                ephemeral.RegisterResourceFileReader(subReader, entry.fileName, entry.path, subReader.FullPath);
            }
        }

        foreach (var segment in BundleFile.FindFollowingSegments(reader.BaseStream, bundleFile))
        {
            using var segReader = BundleFile.OpenSegmentReader(reader, segment);
            if (segReader.FileType == FileType.BundleFile)
            {
                LoadBundleIntoEphemeralLocked(segReader, originalPath, ephemeral, addedFiles);
            }
        }
    }

    private void CollectNewFilesLocked(AssetsManager ephemeral, int startIndex, List<SerializedFile> addedFiles)
    {
        lock (ephemeral.loadLock)
        {
            for (int i = startIndex; i < ephemeral.assetsFileList.Count; i++)
            {
                var sf = ephemeral.assetsFileList[i];
                if (sf == null)
                {
                    continue;
                }

                ApplyVersionAndTypeTrees(sf, bundleUnityRevision: null);
                addedFiles.Add(sf);
            }
        }
    }

    private static void AddSerializedFileLocked(AssetsManager ephemeral, SerializedFile sf, List<SerializedFile> addedFiles)
    {
        lock (ephemeral.loadLock)
        {
            ephemeral.assetsFileList.Add(sf);
        }
        addedFiles.Add(sf);
    }

    private void ApplyVersionAndTypeTrees(SerializedFile sf, string? bundleUnityRevision)
    {
        if (sf.header.m_Version < SerializedFileFormatVersion.Unknown_7 || sf.IsVersionStripped)
        {
            if (!string.IsNullOrWhiteSpace(bundleUnityRevision))
            {
                sf.SetVersion(bundleUnityRevision);
            }
            else if (!string.IsNullOrWhiteSpace(_mainAssetsManager.SpecifyUnityVersion))
            {
                sf.SetVersion(_mainAssetsManager.SpecifyUnityVersion);
            }
        }

        var store = _mainAssetsManager.TypeTreeStore;
        if (store != null && store.Count > 0 && sf.ExternalTypeTreeCount > 0)
        {
            sf.ResolveExternalTypeTrees(store);
        }
    }

    private static void IndexRelevantObjectsForShaderResolution(AssetsManager ephemeral, SerializedFile sf)
    {
        if (sf.m_Objects == null || sf.m_Objects.Count == 0)
        {
            return;
        }

        for (int i = 0; i < sf.m_Objects.Count; i++)
        {
            var info = sf.m_Objects[i];
            if (info == null || !IsShaderResolutionAssetClass(info.classID))
            {
                continue;
            }

            ephemeral.ProjectIndex.AddRecord(
                serializedFileName: sf.fileName,
                originalPath: sf.originalPath,
                pathId: info.m_PathID,
                name: string.Empty,
                type: (ClassIDType)info.classID,
                byteStart: info.byteStart,
                byteSize: info.byteSize,
                unityVersion: sf.unityVersion,
                sourceFile: sf);
        }
    }

    private static bool IsShaderResolutionAssetClass(int classId) => (ClassIDType)classId is
        ClassIDType.Shader
        or ClassIDType.Material
        or ClassIDType.Texture2D
        or ClassIDType.Cubemap
        or ClassIDType.Texture2DArray
        or ClassIDType.Texture3D
        or ClassIDType.Font
        or ClassIDType.MonoScript
        or ClassIDType.MonoBehaviour;

    private static T? TryGetObjectReadOnly<T>(AssetsManager manager, string? serializedFileName, long pathId)
        where T : AssetStudio.Object
    {
        if (string.IsNullOrWhiteSpace(serializedFileName) || pathId == 0)
        {
            return null;
        }

        if (!manager.TryFindSerializedFile(serializedFileName, null, out var sf) || sf == null)
        {
            return null;
        }

        return TryMaterializeFromSerializedFileReadOnly<T>(sf, pathId);
    }

    private static T? TryMaterializeFromSerializedFileReadOnly<T>(SerializedFile sf, long pathId)
        where T : AssetStudio.Object
    {
        if (sf.TryGetObject(pathId, out var existing))
        {
            return existing as T;
        }

        var reader = sf.reader;
        if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        try
        {
            using var localReader = reader.Clone();
            var objectReader = new ObjectReader(localReader, sf, info);
            return AssetsManager.CreateObjectFromReader(objectReader) as T;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    private static T? MaterializeFromEphemeralFile<T>(SerializedFile sf, long pathId, bool cacheInFile)
        where T : AssetStudio.Object
    {
        if (sf.TryGetObject(pathId, out var existing))
        {
            return existing as T;
        }

        var reader = sf.reader;
        if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        try
        {
            using var localReader = reader.Clone();
            var objectReader = new ObjectReader(localReader, sf, info);
            var obj = AssetsManager.CreateObjectFromReader(objectReader);
            if (cacheInFile)
            {
                sf.AddObject(obj);
            }
            return obj as T;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Real shader ephemeral read skipped PathID={pathId} in '{sf.fileName}': {ex.Message}");
            return null;
        }
    }

    private static string BuildSafeEntryPath(string baseDir, string? entryPath)
    {
        var parts = (entryPath ?? string.Empty).Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p != "." && p != ".." && !p.Contains(':'))
            {
                safe.Add(p);
            }
        }

        if (safe.Count == 0)
        {
            return Path.Combine(baseDir, "unnamed");
        }

        return Path.Combine(baseDir, Path.Combine(safe.ToArray()));
    }

    public void Dispose()
    {
        AssetsManager? toDispose;
        lock (_ephemeralLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _openedDiskPaths.Clear();
            _loadedDirectExternals.Clear();
            foreach (var gate in _inFlightDirectExternals.Values)
            {
                gate.Set();
            }
            _inFlightDirectExternals.Clear();
            toDispose = _ephemeralManager;
            _ephemeralManager = null;
        }

        if (toDispose != null)
        {
            try
            {
                toDispose.Dispose();
            }
            catch
            {
                // Best-effort cleanup of wave-local ephemeral bundle streams.
            }
        }
    }
}
