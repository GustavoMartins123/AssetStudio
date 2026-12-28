#nullable enable
using System.Collections.Generic;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class Scene3DDependencyPreloader
{
    private const int MaxShaderDependencyDepth = 4;

    private readonly EphemeralBundleStore _bundleStore;
    private readonly EphemeralObjectMaterializer _materializer;

    public Scene3DDependencyPreloader(
        EphemeralBundleStore bundleStore,
        EphemeralObjectMaterializer materializer)
    {
        _bundleStore = bundleStore;
        _materializer = materializer;
    }

    public static bool AreMaterialTexturesResolvableInMain(AssetsManager mainManager, Material material)
    {
        if (material.m_SavedProperties?.m_TexEnvs is { } texEnvs)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var texPtr = texEnvs[i].Value?.m_Texture;
                if (texPtr == null || texPtr.IsNull)
                {
                    continue;
                }

                if (!texPtr.TryGetAssetsFile(out var targetFile) || targetFile == null)
                {
                    return false;
                }

                if (!targetFile.TryGetObject(texPtr.m_PathID, out _)
                    && mainManager.ProjectIndex.GetHandle(targetFile, texPtr.m_PathID) == null)
                {
                    bool isRuntimeRenderTexture = targetFile.ObjectInfoDic != null
                        && targetFile.ObjectInfoDic.TryGetValue(texPtr.m_PathID, out var texInfo)
                        && texInfo != null
                        && (ClassIDType)texInfo.classID is ClassIDType.RenderTexture or ClassIDType.CustomRenderTexture;
                    if (!isRuntimeRenderTexture)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    public static bool AreAllExternalAssetsResolvableInMain(AssetsManager mainManager, Material material, Shader shader)
    {
        if (!AreMaterialTexturesResolvableInMain(mainManager, material))
        {
            return false;
        }

        if (shader.m_Dependencies is { Length: > 0 } deps)
        {
            for (int i = 0; i < deps.Length; i++)
            {
                var dep = deps[i];
                if (dep == null || dep.IsNull)
                {
                    continue;
                }

                if (!dep.TryGetAssetsFile(out var depFile) || depFile == null)
                {
                    return false;
                }

                if (!depFile.TryGetObject(dep.m_PathID, out _)
                    && mainManager.ProjectIndex.GetHandle(depFile, dep.m_PathID) == null)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public SerializedFile? TryResolveShaderTargetFileEphemerally(
        SerializedFile sourceFile,
        PPtr<Shader> reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.IsNull)
        {
            return null;
        }

        EphemeralBundleStore.CachedBundleEntry? loadedExternalEntry = null;
        if (reference.m_FileID > 0)
        {
            loadedExternalEntry = _bundleStore.EnsureSpecificExternalLoaded(sourceFile, reference.m_FileID, cancellationToken);
        }

        reference.ResetCache();
        if (reference.TryGetAssetsFile(out var target) && target != null)
        {
            if (target.ObjectInfoDic.ContainsKey(reference.m_PathID)
                || reference.m_FileID == 0
                || (reference.m_FileID > 0 && sourceFile.m_Externals != null && reference.m_FileID <= sourceFile.m_Externals.Count
                    && sourceFile.GetStandaloneExternalPath(sourceFile.m_Externals[reference.m_FileID - 1]) != null))
            {
                return target;
            }
        }

        if (loadedExternalEntry != null)
        {
            return EphemeralBundleStore.TryFindSerializedFileInEntry(
                loadedExternalEntry,
                null,
                reference.m_PathID,
                ClassIDType.Shader);
        }

        return null;
    }

    public void PreloadMaterialTextureExternalsInEphemeral(
        Material material,
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        CancellationToken cancellationToken)
    {
        if (material.assetsFile != null && material.m_SavedProperties?.m_TexEnvs is { } texEnvs)
        {
            var openedKeys = new HashSet<(SerializedFile Owner, int FileId)>();
            for (int i = 0; i < texEnvs.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var env = texEnvs[i].Value;
                var texPtr = env?.m_Texture;
                if (texPtr == null || texPtr.IsNull)
                {
                    continue;
                }

                SerializedFile ownerFile = (texEnvOwners != null && env != null && texEnvOwners.TryGetValue(env, out var inheritedOwner))
                    ? inheritedOwner
                    : material.assetsFile;
                if (texPtr.m_FileID > 0 && openedKeys.Add((ownerFile, texPtr.m_FileID)))
                {
                    _bundleStore.EnsureSpecificExternalLoaded(ownerFile, texPtr.m_FileID, cancellationToken);
                }
                texPtr.ResetCache();
            }
        }
    }

    public void PreloadReferencedExternalsInEphemeral(
        Material material,
        Shader shader,
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        CancellationToken cancellationToken)
    {
        PreloadMaterialTextureExternalsInEphemeral(material, texEnvOwners, cancellationToken);
        PreloadShaderDependenciesTransitively(shader, cancellationToken);
    }

    public void PreloadShaderDependenciesTransitively(Shader rootShader, CancellationToken cancellationToken)
    {
        if (rootShader.assetsFile == null || rootShader.m_Dependencies is not { Length: > 0 })
        {
            return;
        }

        var visitedShaders = new HashSet<(SerializedFile File, long PathId)>
        {
            (rootShader.assetsFile, rootShader.m_PathID)
        };
        var openedEntries = new Dictionary<(SerializedFile File, int FileId), EphemeralBundleStore.CachedBundleEntry?>();
        var queue = new Queue<(Shader Shader, int Depth)>();
        queue.Enqueue((rootShader, 0));

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentShader, depth) = queue.Dequeue();
            var ownerFile = currentShader.assetsFile;
            var deps = currentShader.m_Dependencies;
            if (ownerFile == null || deps == null || deps.Length == 0)
            {
                continue;
            }

            for (int i = 0; i < deps.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dep = deps[i];
                if (dep == null || dep.IsNull)
                {
                    continue;
                }

                EphemeralBundleStore.CachedBundleEntry? loadedEntry = null;
                if (dep.m_FileID > 0)
                {
                    var key = (ownerFile, dep.m_FileID);
                    if (!openedEntries.TryGetValue(key, out loadedEntry))
                    {
                        loadedEntry = _bundleStore.EnsureSpecificExternalLoaded(ownerFile, dep.m_FileID, cancellationToken);
                        openedEntries[key] = loadedEntry;
                    }
                }

                dep.ResetCache();

                if (depth + 1 < MaxShaderDependencyDepth)
                {
                    SerializedFile? depFile = dep.TryGetAssetsFile(out var resolvedDepFile)
                        ? resolvedDepFile
                        : null;
                    if (depFile == null && loadedEntry != null)
                    {
                        depFile = EphemeralBundleStore.TryFindSerializedFileInEntry(
                            loadedEntry,
                            requestedLeafFileName: null,
                            dep.m_PathID,
                            ClassIDType.Shader);
                    }

                    if (depFile != null && visitedShaders.Add((depFile, dep.m_PathID)))
                    {
                        var depShader = _materializer.MaterializeFromEphemeralFile<Shader>(depFile, dep.m_PathID, cacheInFile: false);
                        if (depShader?.m_Dependencies is { Length: > 0 })
                        {
                            queue.Enqueue((depShader, depth + 1));
                        }
                    }
                }
            }
        }
    }
}
