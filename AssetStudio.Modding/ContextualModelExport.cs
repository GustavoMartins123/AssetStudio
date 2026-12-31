using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.Modding;

internal sealed record ModelExportGroupReference(string Id, string? Name, Func<ModelExportGroup> Resolve);

internal sealed record ModelExportGroup(
    string? Name,
    GameObject? Root,
    IReadOnlyList<Mesh> Meshes,
    IReadOnlyList<Renderer>? Renderers,
    Avatar? Avatar,
    IReadOnlyList<float[]?>? PartTransforms = null,
    IReadOnlyList<IReadOnlyList<Material>>? PartMaterials = null,
    IReadOnlyList<string>? PartNames = null);

internal static class ContextualModelExport
{
    internal static bool CanExport(ClassIDType type) => type is ClassIDType.Mesh or ClassIDType.Animator or ClassIDType.Avatar;

    internal static Hierarchy? PrepareHierarchy(
        AssetsManager manager, IReadOnlyList<AssetHandle> selection, CancellationToken cancellationToken)
    {
        if (!manager.LazyLoading)
        {
            return null;
        }

        var meshOwners = new Dictionary<(SerializedFile File, long PathId), List<AssetHandle>>();
        foreach (var handle in selection)
        {
            if (handle.Type == ClassIDType.Mesh && handle.SourceFile != null)
            {
                meshOwners.TryAdd((handle.SourceFile, handle.PathID), new List<AssetHandle>());
            }
        }

        if (meshOwners.Count > 0)
        {
            SerializedFile[] files;
            lock (manager.loadLock)
            {
                files = manager.assetsFileList.ToArray();
            }

            // Index the owning components in serialized order without loading unselected mesh payloads.
            foreach (var file in files)
            {
                foreach (var obj in file.m_Objects)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((ClassIDType)obj.classID is not (ClassIDType.MeshFilter or ClassIDType.SkinnedMeshRenderer))
                    {
                        continue;
                    }

                    var handle = manager.ProjectIndex.GetHandle(file, obj.m_PathID);
                    var mesh = manager.ResolveHandle(handle) switch
                    {
                        MeshFilter filter => filter.m_Mesh,
                        SkinnedMeshRenderer renderer => renderer.m_Mesh,
                        _ => null
                    };
                    if (handle != null && mesh != null && !mesh.IsNull && mesh.TryGetAssetsFile(out var meshFile)
                        && meshOwners.TryGetValue((meshFile, mesh.m_PathID), out var owners))
                    {
                        owners.Add(handle);
                    }
                }
            }
        }

        return new Hierarchy(manager, meshOwners);
    }

    internal sealed class Hierarchy(
        AssetsManager manager, Dictionary<(SerializedFile File, long PathId), List<AssetHandle>> meshOwners)
    {
        internal IDisposable SuspendEviction() => manager.LruCache.SuspendEviction();

        internal ModelExportGroupReference? FindGroup(Mesh mesh)
        {
            if (!meshOwners.TryGetValue((mesh.assetsFile, mesh.m_PathID), out var owners))
            {
                return null;
            }

            foreach (var handle in owners)
            {
                if (manager.ResolveHandle(handle) is not Component component || !component.m_GameObject.TryGet(out var owner))
                {
                    throw new InvalidDataException($"The owner of mesh '{mesh.m_Name}' could not be resolved.");
                }

                ModelConverter.HydrateGameObjectComponents(owner);
                Renderer? renderer = component is SkinnedMeshRenderer skinned ? skinned : owner.m_MeshRenderer;
                if (renderer != null)
                {
                    var root = AssetExportService.FindHierarchyModelRoot(mesh, owner,
                        new HashSet<GameObject>(ReferenceEqualityComparer.Instance), ModelConverter.HydrateGameObjectComponents);
                    return new ModelExportGroupReference(GetHierarchyGroupId(root.GameObject), root.Name,
                        () => DescribeGroup(AssetExportService.BuildHierarchyModelGroup(
                            mesh, renderer, root, hydrateComponents: ModelConverter.HydrateGameObjectComponents)));
                }
            }

            return null;
        }
    }

    internal static bool Export(
        AssetItem item,
        string exportPath,
        ExportConversionContext context,
        ExportOptionsState options,
        Hierarchy? hierarchy = null,
        Action<GltfExportStatistics>? gltfStats = null,
        bool useLoadedHierarchy = true,
        Func<AssetItem, ModelExportGroupReference?>? findIndexedGroup = null,
        Func<Material, string, PPtr<Texture>?, Texture2D?>? textureResolver = null)
    {
        if (AssetExportService.ShouldSkipConvertedAsset(item))
        {
            return false;
        }

        using var eviction = hierarchy?.SuspendEviction();
        var name = AssetExportService.GetExportFileName(item);
        var modelExtension = AssetExportService.GetModelFileExtension(options);
        switch (item.Asset)
        {
            case Mesh mesh:
            {
                var indexed = findIndexedGroup?.Invoke(item);
                using var meshLease = mesh.AcquireProcessedDataLease();
                if (mesh.m_VertexCount <= 0 || mesh.m_Vertices is not { Length: > 0 })
                {
                    Logger.Info($"Skipping empty 0-vertex mesh '{mesh.m_Name}' (PathID: {mesh.m_PathID}).");
                    return false;
                }

                if (indexed != null)
                {
                    return WriteGroup(indexed);
                }

                var group = hierarchy?.FindGroup(mesh);
                if (hierarchy == null && useLoadedHierarchy && context.EagerModelGroupsByMesh.TryGetValue(mesh, out var eager))
                {
                    group = new ModelExportGroupReference(GetHierarchyGroupId(eager.RootGameObject!),
                        eager.GroupName, () => DescribeGroup(eager));
                }

                if (group != null)
                {
                    return WriteGroup(group);
                }

                if (item.TreeNode?.GameObject is { } gameObject)
                {
                    var animator = FindAnimator(item);
                    var convert = animator != null
                        ? new ModelConverter(animator, options.ConvertTextureFormat, textureResolver: textureResolver)
                        : new ModelConverter(gameObject, options.ConvertTextureFormat, textureResolver: textureResolver);
                    if (convert.MeshList.Count == 0)
                    {
                        throw new InvalidDataException($"The hierarchy for mesh '{name}' contains no writable geometry.");
                    }
                    return WriteModel(name, convert, mesh);
                }

                return WriteAsset(name, ".obj", path => AssetExportService.ExportMeshToObj(mesh, path));
            }
            case Animator animator:
            {
                var indexed = findIndexedGroup?.Invoke(item);
                bool exportedModel;
                if (indexed != null)
                {
                    exportedModel = WriteGroup(indexed);
                }
                else
                {
                    var convert = new ModelConverter(animator, options.ConvertTextureFormat, textureResolver: textureResolver);
                    GameObject? root = null;
                    animator.m_GameObject?.TryGet(out root);
                    exportedModel = convert.MeshList.Count > 0 && WriteModel(name, convert, (Object?)root ?? animator);
                }

                var exportedAvatar = animator.m_Avatar != null && animator.m_Avatar.TryGet(out var avatar)
                    && WriteAsset(avatar.m_Name, ".asset", path => AssetExportHelper.ExportAvatar(avatar, path));
                return exportedModel || exportedAvatar;
            }
            case Avatar avatar:
            {
                var indexed = findIndexedGroup?.Invoke(item);
                var exportedAvatar = WriteAsset(name, ".asset", path => AssetExportHelper.ExportAvatar(avatar, path));
                var exportedModel = indexed != null && WriteGroup(indexed);
                return exportedAvatar || exportedModel;
            }
            default:
                return false;
        }

        bool WriteGroup(ModelExportGroupReference group)
        {
            if (!context.TryClaimModelGroup(exportPath, group.Id))
            {
                return false;
            }

            var groupName = !string.IsNullOrWhiteSpace(group.Name) ? group.Name : name;
            var resolved = group.Resolve();
            var convert = CreateGroupModel(resolved, AssetExportService.FixFileName(groupName), options,
                textureResolver: textureResolver);
            if (convert.MeshList.Count == 0)
            {
                throw new InvalidDataException($"Model group '{groupName}' contains no writable geometry.");
            }
            return WriteModel(groupName, convert, resolved.Root, resolved);
        }

        bool WriteModel(string modelName, IImported convert, Object? source, ModelExportGroup? group = null)
        {
            if (!context.TryGetAssetFilePath(exportPath, modelName, modelExtension, item, out var path))
            {
                return false;
            }

            context.EnsureExportDirectory(exportPath);
            using var outputs = context.DryRun ? null : new ModelExportFiles(exportPath);
            var files = new List<string>();
            var stats = gltfStats != null ? new List<GltfExportStatistics>() : null;
            var groupIdentity = options.ExportUnityMeta ? GetGroupIdentity(convert, group) : string.Empty;
            AssetExportService.ExportModel(convert, path, options, exportedFilePaths: files,
                gltfStats: stats == null ? null : stats.Add, dryRun: context.DryRun,
                modelGuid: (format, clip) => ComputeModelGuid(item.Type, source, groupIdentity, format, clip, options),
                stageOutputPath: outputs == null ? null : outputs.Stage);
            if (outputs != null)
            {
                lock (context.ModelOutputLock)
                {
                    outputs.Publish(files, context.OverwriteExistingFiles);
                }
            }
            foreach (var file in files)
            {
                context.FileExported?.Invoke(item, file);
            }
            if (stats != null)
            {
                foreach (var statistic in stats)
                {
                    gltfStats?.Invoke(statistic);
                }
            }
            return true;
        }

        bool WriteAsset(string assetName, string extension, Func<string, bool> write)
        {
            if (!context.TryGetAssetFilePath(exportPath, assetName, extension, item, out var path))
            {
                return false;
            }

            if (!context.DryRun)
            {
                context.EnsureExportDirectory(exportPath);
                using var outputs = new ModelExportFiles(exportPath);
                if (!write(outputs.Stage(path)))
                {
                    return false;
                }
                lock (context.ModelOutputLock)
                {
                    outputs.Publish(new[] { path }, context.OverwriteExistingFiles);
                }
            }
            context.FileExported?.Invoke(item, path);
            return true;
        }
    }

    private static string GetHierarchyGroupId(GameObject root) => $"eager:{AssetHandle.BuildUniqueID(root.assetsFile, root.m_PathID)}";

    private static ModelExportGroup DescribeGroup(EagerModelGroupEntry group)
        => new(group.GroupName, group.RootGameObject, group.Meshes, group.Renderers, group.Avatar);

    private static string GetGroupIdentity(IImported model, ModelExportGroup? group)
    {
        var meshPaths = model.MeshList.Select(mesh => mesh.Path).OrderBy(path => path, StringComparer.Ordinal);
        var meshPathIdentity = string.Join('|', meshPaths.Select(path => $"{path?.Length ?? 0}:{path}"));
        if (group == null || group.Root != null)
        {
            return meshPathIdentity;
        }

        var meshSources = group.Meshes.Select(mesh => UnityProjectGuidUtility.ComputeAssetGuid("mesh", mesh.assetsFile?.fileName, mesh.m_PathID));
        return $"{meshPathIdentity}|{string.Join(',', meshSources.OrderBy(id => id, StringComparer.Ordinal))}";
    }

    private static string ComputeModelGuid(
        ClassIDType type, Object? source, string groupIdentity, ModelExportFormat format, string? clip, ExportOptionsState options)
    {
        var representation = format == ModelExportFormat.Fbx
            ? string.Create(CultureInfo.InvariantCulture, $"{options.FbxVersion}/{options.FbxFormat}/{options.CastToBone}/{options.BoneSize}")
            : string.Empty;
        var variant = string.Create(CultureInfo.InvariantCulture,
            $"{groupIdentity}|{representation}|{options.ConvertTextureFormat}|{options.ScaleFactor}|{options.CombineMeshes}|{options.ExportSkins}|{options.ExportBlendShape}|{options.ExportAnimations}|{options.ExportAnimationsSplit}|{clip}");
        return UnityProjectGuidUtility.ComputeAssetGuid($"contextual-model/{type}/{format}",
            source?.assetsFile?.fileName, source?.m_PathID ?? 0, variant);
    }

    internal static ModelConverter CreateGroupModel(
        ModelExportGroup group,
        string? fileName,
        ExportOptionsState options,
        AnimationClip[]? clips = null,
        Func<Material, string, PPtr<Texture>?, Texture2D?>? textureResolver = null)
        => ModelConverter.CreateFromModelGroup(
            !string.IsNullOrWhiteSpace(group.Name) ? group.Name : fileName,
            group.Root,
            group.Meshes,
            group.Renderers,
            group.Avatar,
            clips,
            options.ConvertTextureFormat,
            combineMeshes: false,
            partTransforms: group.PartTransforms,
            partMaterials: group.PartMaterials,
            partNames: group.PartNames,
            textureResolver: textureResolver);

    internal static Animator? FindAnimator(AssetItem item)
    {
        for (var node = item.TreeNode; node != null; node = node.Parent)
        {
            if (node.GameObject?.m_Animator is { } animator)
            {
                return animator;
            }
        }

        return item.TreeNode != null ? FindInChildren(item.TreeNode) : null;

        static Animator? FindInChildren(GameObjectNode node)
        {
            if (node.GameObject?.m_Animator is { } animator)
            {
                return animator;
            }
            foreach (var child in node.Children)
            {
                var childAnimator = FindInChildren(child);
                if (childAnimator != null)
                {
                    return childAnimator;
                }
            }
            return null;
        }
    }
}
