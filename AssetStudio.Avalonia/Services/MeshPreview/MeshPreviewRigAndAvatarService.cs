#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.MeshPreview;

internal sealed class MeshPreviewRigAndAvatarService
{
    private readonly IMeshPreviewServices _services;

    public MeshPreviewRigAndAvatarService(IMeshPreviewServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    private IMeshPreviewHost Host => _services.Host;

    public List<string> LoadAvatarMeshAssetIdsForPreview(Avatar avatar)
    {
        if (!Host.AssetsManager.LazyLoading || avatar.assetsFile == null || Host.CurrentScanResult == null)
        {
            return new List<string>();
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return new List<string>();
        }

        var avatarAssetId = AssetHandle.BuildUniqueID(avatar.assetsFile, avatar.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(Host.CurrentScanResult);
        return Host.SqliteCache.LoadAvatarMeshAssetIds(folderPath, signature, avatarAssetId);
    }

    public void CacheAvatarMeshRelation(Avatar avatar, Mesh mesh)
    {
        lock (Host.PreviewCacheLock)
        {
            Host.AvatarMeshCache ??= new WeakPreviewObjectCache<Avatar, Mesh>();
            Host.AvatarMeshCache[avatar] = mesh;

            Host.AvatarMeshesCache ??= new WeakPreviewObjectListCache<Avatar, Mesh>();
            Host.AvatarMeshesCache.AddUnique(avatar, mesh, MeshPreviewGeometryHelpers.AreSamePreviewObject);

            Host.MeshAvatarCache ??= new WeakPreviewObjectCache<Mesh, Avatar>();
            Host.MeshAvatarCache[mesh] = avatar;
        }
    }

    public Mesh? ResolveFirstMeshForAvatar(Avatar avatar)
    {
        lock (Host.PreviewCacheLock)
        {
            if (Host.AvatarMeshesCache != null
                && Host.AvatarMeshesCache.TryGetValue(avatar, out var cachedMeshes)
                && cachedMeshes.Count > 0)
            {
                return cachedMeshes[0];
            }

            if (Host.AvatarMeshCache != null
                && Host.AvatarMeshCache.TryGetValue(avatar, out var cachedMesh)
                && cachedMesh != null)
            {
                return cachedMesh;
            }
        }

        foreach (var meshId in LoadAvatarMeshAssetIdsForPreview(avatar))
        {
            var mesh = _services.Coordinator.ResolveMeshPreviewCandidate(meshId);
            if (mesh == null)
            {
                continue;
            }

            CacheAvatarMeshRelation(avatar, mesh);
            return mesh;
        }

        return Host.AssetsManager.LazyLoading ? null : FindMeshesForAvatar(avatar).FirstOrDefault();
    }

    public Dictionary<string, List<string>> LoadAvatarMeshAssetIdsByAvatarIdsForPreview(IReadOnlyList<string> avatarIds)
    {
        if (!Host.AssetsManager.LazyLoading || Host.CurrentScanResult == null || avatarIds.Count == 0)
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }

        var signature = Host.SqliteCache.GetFolderSignature(Host.CurrentScanResult);
        return Host.SqliteCache.LoadAvatarMeshAssetIdsByAvatarIds(folderPath, signature, avatarIds);
    }

    public SkinnedMeshRenderer? FindSkinnedRendererForAvatarMesh(Avatar? avatar, Mesh mesh)
    {
        if (mesh.assetsFile == null)
        {
            return null;
        }

        var semanticRenderers = TryLoadSkinnedRenderersForMeshFromSemanticCache(mesh);
        if (semanticRenderers.Count > 0)
        {
            return semanticRenderers
                .OrderByDescending(renderer => ScoreSkinnedRendererForMesh(renderer, avatar, mesh))
                .FirstOrDefault();
        }

        var meshAssetId = AssetHandle.BuildUniqueID(mesh.assetsFile, mesh.m_PathID);
        var localMatches = new List<SkinnedMeshRenderer>();
        var snapshot = mesh.assetsFile.SnapshotObjects();
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] is SkinnedMeshRenderer smr
                && smr.m_Mesh != null
                && !smr.m_Mesh.IsNull
                && MeshPreviewDependencyService.TryPPtrMatchTarget(
                    mesh.assetsFile,
                    smr.m_Mesh.m_FileID,
                    smr.m_Mesh.m_PathID,
                    mesh,
                    meshAssetId))
            {
                localMatches.Add(smr);
            }
        }

        if (localMatches.Count > 0)
        {
            return localMatches
                .OrderByDescending(renderer => ScoreSkinnedRendererForMesh(renderer, avatar, mesh))
                .FirstOrDefault();
        }

        return null;
    }

    public List<SkinnedMeshRenderer> TryLoadSkinnedRenderersForMeshFromSemanticCache(Mesh mesh)
    {
        if (!Host.AssetsManager.LazyLoading || mesh.assetsFile == null)
        {
            return new List<SkinnedMeshRenderer>();
        }

        lock (Host.PreviewCacheLock)
        {
            Host.MeshSkinnedRenderersCache ??= new WeakPreviewObjectListCache<Mesh, SkinnedMeshRenderer>();
            if (Host.MeshSkinnedRenderersCache.TryGetValue(mesh, out var cachedRenderers))
            {
                return new List<SkinnedMeshRenderer>(cachedRenderers);
            }
        }

        if (Host.CurrentScanResult == null)
        {
            return new List<SkinnedMeshRenderer>();
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return new List<SkinnedMeshRenderer>();
        }

        var meshAssetId = AssetHandle.BuildUniqueID(mesh.assetsFile, mesh.m_PathID);
        if (string.IsNullOrWhiteSpace(meshAssetId))
        {
            return new List<SkinnedMeshRenderer>();
        }

        var signature = Host.SqliteCache.GetFolderSignature(Host.CurrentScanResult);
        var rendererIds = Host.SqliteCache.LoadMeshRendererAssetIds(folderPath, signature, meshAssetId, "SkinnedMeshRenderer");
        var renderers = new List<SkinnedMeshRenderer>();
        var seenRendererIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rendererId in rendererIds)
        {
            if (string.IsNullOrWhiteSpace(rendererId) || !seenRendererIds.Add(rendererId))
            {
                continue;
            }

            var handle = Host.AssetsManager.ProjectIndex.GetHandle(rendererId);
            if (handle == null)
            {
                continue;
            }

            if (Host.ResolveSemanticRelationHandleForPreview(handle) is SkinnedMeshRenderer renderer)
            {
                renderers.Add(renderer);
            }
        }

        lock (Host.PreviewCacheLock)
        {
            Host.MeshSkinnedRenderersCache ??= new WeakPreviewObjectListCache<Mesh, SkinnedMeshRenderer>();
            Host.MeshSkinnedRenderersCache[mesh] = renderers;
        }

        return new List<SkinnedMeshRenderer>(renderers);
    }

    private static int ScoreSkinnedRendererForMesh(SkinnedMeshRenderer renderer, Avatar? avatar, Mesh mesh)
    {
        var score = 1000;
        if (renderer.m_Bones != null && mesh.m_BindPose != null)
        {
            if (renderer.m_Bones.Length == mesh.m_BindPose.Length)
            {
                score += 150;
            }
            else if (renderer.m_Bones.Length > 0)
            {
                score += 25;
            }
        }

        if (avatar != null && renderer.assetsFile == avatar.assetsFile)
        {
            score += 20;
        }

        return score;
    }

    public static bool TryBuildSkeletonFromSkinnedRenderer(
        Avatar? avatar,
        Mesh mesh,
        SkinnedMeshRenderer renderer,
        out global::OpenTK.Mathematics.Vector3[] bonePositions,
        out int[] parentIndices,
        out string[] boneNames)
    {
        bonePositions = Array.Empty<global::OpenTK.Mathematics.Vector3>();
        parentIndices = Array.Empty<int>();
        boneNames = Array.Empty<string>();

        if (renderer.assetsFile == null
            || renderer.m_Bones == null
            || renderer.m_Bones.Length == 0
            || mesh.m_BindPose == null
            || mesh.m_BindPose.Length == 0)
        {
            return false;
        }

        var boneCount = Math.Min(renderer.m_Bones.Length, mesh.m_BindPose.Length);
        if (boneCount <= 0)
        {
            return false;
        }

        var boneTransforms = new Transform?[boneCount];
        var transformIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < boneCount; i++)
        {
            var transform = SemanticGraphService.ResolveTransformBackground(renderer.assetsFile, renderer.m_Bones[i]);
            boneTransforms[i] = transform;
            var transformId = GetTransformRelationId(renderer.assetsFile, renderer.m_Bones[i], transform);
            if (!string.IsNullOrEmpty(transformId) && !transformIndexById.ContainsKey(transformId))
            {
                transformIndexById[transformId] = i;
            }
        }

        if (transformIndexById.Count == 0)
        {
            return false;
        }

        bonePositions = new global::OpenTK.Mathematics.Vector3[boneCount];
        parentIndices = new int[boneCount];
        boneNames = new string[boneCount];
        Array.Fill(parentIndices, -1);

        for (var i = 0; i < boneCount; i++)
        {
            bonePositions[i] = GetBindPosePosition(mesh.m_BindPose[i]);
            boneNames[i] = GetTransformDisplayName(renderer.assetsFile, boneTransforms[i])
                ?? (mesh.m_BoneNameHashes != null && i < mesh.m_BoneNameHashes.Length
                    ? avatar?.FindBonePath(mesh.m_BoneNameHashes[i]) ?? string.Empty
                    : string.Empty);
        }

        for (var i = 0; i < boneCount; i++)
        {
            var current = boneTransforms[i];
            if (current?.m_Father == null || current.m_Father.IsNull)
            {
                continue;
            }

            var visitedParents = new HashSet<long> { current.m_PathID };
            var walk = current;
            for (var depth = 0; walk?.m_Father != null && !walk.m_Father.IsNull && depth < 64; depth++)
            {
                var sourceFile = walk.assetsFile ?? renderer.assetsFile;
                var parentTransform = SemanticGraphService.ResolveTransformBackground(sourceFile, walk.m_Father);
                if (parentTransform == null || !visitedParents.Add(parentTransform.m_PathID))
                {
                    break;
                }

                var parentId = SemanticGraphService.GetSemanticAssetId(parentTransform);
                if (!string.IsNullOrEmpty(parentId) && transformIndexById.TryGetValue(parentId, out var parentIndex))
                {
                    parentIndices[i] = parentIndex;
                    break;
                }

                walk = parentTransform;
            }
        }

        return parentIndices.Any(index => index >= 0);
    }

    public static List<Transform> CollectAncestorAndFileAnimatorRoots(
        SerializedFile sourceFile,
        SkinnedMeshRenderer renderer)
    {
        var roots = new List<Transform>();
        var seenIds = new HashSet<long>();

        void TryAddAnimatorTransform(Animator? anim)
        {
            if (anim == null)
            {
                return;
            }

            var animFile = anim.assetsFile ?? sourceFile;
            var animGo = SemanticGraphService.ResolveGameObjectBackground(animFile, anim.m_GameObject);
            var animTr = animGo != null ? SemanticGraphService.ResolveTransformForGameObjectBackground(animFile, animGo) : null;
            if (animTr != null && seenIds.Add(animTr.m_PathID))
            {
                roots.Add(animTr);
            }
        }

        var objs = sourceFile.SnapshotObjects();
        foreach (var anim in objs.OfType<Animator>())
        {
            TryAddAnimatorTransform(anim);
        }

        return roots;
    }

    public static bool TryBuildTransformHierarchySkeletonForMesh(
        Mesh mesh,
        SkinnedMeshRenderer renderer,
        HashSet<uint>? preferredClipBindingPaths,
        out AvatarDefaultSkeletonData skeleton,
        out Dictionary<long, int> transformPathIdToNodeIdx)
    {
        skeleton = null!;
        transformPathIdToNodeIdx = new Dictionary<long, int>();

        var sourceFile = renderer?.assetsFile ?? mesh?.assetsFile;
        if (sourceFile == null || renderer?.m_Bones == null || renderer.m_Bones.Length == 0)
        {
            return false;
        }

        var requiredTransforms = new List<Transform>(renderer.m_Bones.Length + 1);
        for (var i = 0; i < renderer.m_Bones.Length; i++)
        {
            var tr = SemanticGraphService.ResolveTransformBackground(sourceFile, renderer.m_Bones[i]);
            if (tr != null)
            {
                requiredTransforms.Add(tr);
            }
        }

        if (renderer.m_RootBone != null && !renderer.m_RootBone.IsNull)
        {
            var rootBoneTr = SemanticGraphService.ResolveTransformBackground(sourceFile, renderer.m_RootBone);
            if (rootBoneTr != null)
            {
                requiredTransforms.Add(rootBoneTr);
            }
        }

        if (requiredTransforms.Count == 0)
        {
            return false;
        }

        var animatorRoots = CollectAncestorAndFileAnimatorRoots(sourceFile, renderer);
        var animatorRootIds = new HashSet<long>(animatorRoots.Select(t => t.m_PathID));

        var seed = requiredTransforms[0];
        var visited = new HashSet<long>();
        Transform? topTransform = seed;
        Transform? outermostAnimator = null;
        for (var cur = seed; cur != null && visited.Add(cur.m_PathID);)
        {
            topTransform = cur;
            if (animatorRootIds.Contains(cur.m_PathID))
            {
                outermostAnimator = cur;
            }

            if (cur.m_Father == null || cur.m_Father.IsNull)
            {
                break;
            }

            cur = SemanticGraphService.ResolveTransformBackground(cur.assetsFile ?? sourceFile, cur.m_Father);
        }

        var skeletonRoot = outermostAnimator ?? topTransform;
        if (skeletonRoot == null)
        {
            return false;
        }

        return MeshPreviewSkeletonBuilder.TryBuildSkeletonFromTransformHierarchy(
            sourceFile,
            skeletonRoot,
            requiredTransforms,
            animatorRoots,
            preferredClipBindingPaths,
            out skeleton,
            out transformPathIdToNodeIdx);
    }

    private static string GetTransformRelationId(SerializedFile sourceFile, PPtr<Transform> transformPtr, Transform? transform)
    {
        var transformId = SemanticGraphService.GetSemanticAssetId(transform);
        if (!string.IsNullOrEmpty(transformId))
        {
            return transformId;
        }

        return SemanticGraphService.GetSemanticAssetIdFromPPtr(sourceFile, transformPtr, ClassIDType.Transform);
    }

    private static string? GetTransformDisplayName(SerializedFile sourceFile, Transform? transform)
    {
        if (transform == null)
        {
            return null;
        }

        var transformSource = transform.assetsFile ?? sourceFile;
        var gameObject = SemanticGraphService.ResolveGameObjectBackground(transformSource, transform.m_GameObject);
        return string.IsNullOrWhiteSpace(gameObject?.m_Name) ? null : gameObject.m_Name;
    }

    public static global::OpenTK.Mathematics.Vector3 GetBindPosePosition(AssetStudio.Matrix4x4 bindPose)
    {
        return MeshPreviewSkeletonBuilder.GetBindPosePosition(bindPose);
    }

    public Mesh? FindBestMeshForAvatar(Avatar avatar)
    {
        return FindMeshesForAvatar(avatar).FirstOrDefault();
    }

    public Avatar? FindBestAvatarForMesh(Mesh mesh)
    {
        lock (Host.PreviewCacheLock)
        {
            if (Host.MeshAvatarCache != null && Host.MeshAvatarCache.TryGetValue(mesh, out var avatar) && avatar != null)
            {
                return avatar;
            }
        }

        return TryLoadAvatarsForMeshFromSemanticCache(mesh).FirstOrDefault();
    }

    public Mesh? GetCachedMeshForAvatar(Avatar avatar)
    {
        return ResolveFirstMeshForAvatar(avatar);
    }

    public static WeakPreviewObjectListCache<Avatar, Mesh> BuildAvatarMeshListCache(Dictionary<Avatar, Mesh?>? singleMeshCache)
    {
        var result = new WeakPreviewObjectListCache<Avatar, Mesh>();
        if (singleMeshCache == null)
        {
            return result;
        }

        foreach (var entry in singleMeshCache)
        {
            result[entry.Key] = entry.Value != null
                ? new List<Mesh> { entry.Value }
                : new List<Mesh>();
        }

        return result;
    }

    public List<Mesh> FindMeshesForAvatar(Avatar avatar)
    {
        var meshes = new List<Mesh>();
        lock (Host.PreviewCacheLock)
        {
            if (Host.AvatarMeshesCache != null
                && Host.AvatarMeshesCache.TryGetValue(avatar, out var cachedMeshes)
                && cachedMeshes.Count > 0)
            {
                return new List<Mesh>(cachedMeshes);
            }

            if (Host.AvatarMeshCache != null
                && Host.AvatarMeshCache.TryGetValue(avatar, out var cachedMesh)
                && cachedMesh != null)
            {
                meshes.Add(cachedMesh);
            }
        }

        foreach (var mesh in TryLoadMeshesForAvatarFromSemanticCache(avatar))
        {
            if (!meshes.Any(existing => ReferenceEquals(existing, mesh)))
            {
                meshes.Add(mesh);
            }
        }

        if (meshes.Count > 0)
        {
            lock (Host.PreviewCacheLock)
            {
                Host.AvatarMeshesCache ??= new WeakPreviewObjectListCache<Avatar, Mesh>();
                Host.AvatarMeshesCache[avatar] = meshes;

                Host.AvatarMeshCache ??= new WeakPreviewObjectCache<Avatar, Mesh>();
                Host.AvatarMeshCache[avatar] = meshes[0];

                Host.MeshAvatarCache ??= new WeakPreviewObjectCache<Mesh, Avatar>();
                foreach (var mesh in meshes)
                {
                    Host.MeshAvatarCache[mesh] = avatar;
                }
            }
        }

        return meshes;
    }

    public List<Mesh> TryLoadMeshesForAvatarFromSemanticCache(Avatar avatar)
    {
        var meshes = new List<Mesh>();
        if (!Host.AssetsManager.LazyLoading || avatar.assetsFile == null || Host.CurrentScanResult == null)
        {
            return meshes;
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return meshes;
        }

        var avatarAssetId = AssetHandle.BuildUniqueID(avatar.assetsFile, avatar.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(Host.CurrentScanResult);
        var meshIds = Host.SqliteCache.LoadAvatarMeshAssetIds(folderPath, signature, avatarAssetId);
        var seenMeshIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var meshId in meshIds)
        {
            if (string.IsNullOrWhiteSpace(meshId) || !seenMeshIds.Add(meshId))
            {
                continue;
            }

            var handle = Host.AssetsManager.ProjectIndex.GetHandle(meshId);
            if (handle == null)
            {
                continue;
            }

            if (Host.ResolveSemanticRelationHandleForPreview(handle) is Mesh mesh)
            {
                meshes.Add(mesh);
            }
        }

        return meshes;
    }

    public List<Avatar> TryLoadAvatarsForMeshFromSemanticCache(Mesh mesh)
    {
        var avatars = new List<Avatar>();
        if (!Host.AssetsManager.LazyLoading || mesh.assetsFile == null || Host.CurrentScanResult == null)
        {
            return avatars;
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return avatars;
        }

        var meshAssetId = AssetHandle.BuildUniqueID(mesh.assetsFile, mesh.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(Host.CurrentScanResult);
        var avatarIds = Host.SqliteCache.LoadMeshAvatarAssetIds(folderPath, signature, meshAssetId);
        var seenAvatarIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var avatarId in avatarIds)
        {
            if (string.IsNullOrWhiteSpace(avatarId) || !seenAvatarIds.Add(avatarId))
            {
                continue;
            }

            var handle = Host.AssetsManager.ProjectIndex.GetHandle(avatarId);
            if (handle == null)
            {
                continue;
            }

            if (Host.ResolveSemanticRelationHandleForPreview(handle) is Avatar avatar)
            {
                avatars.Add(avatar);
            }
        }

        if (avatars.Count > 0)
        {
            lock (Host.PreviewCacheLock)
            {
                Host.MeshAvatarCache ??= new WeakPreviewObjectCache<Mesh, Avatar>();
                Host.MeshAvatarCache[mesh] = avatars[0];

                Host.AvatarMeshCache ??= new WeakPreviewObjectCache<Avatar, Mesh>();
                Host.AvatarMeshesCache ??= new WeakPreviewObjectListCache<Avatar, Mesh>();
                foreach (var avatar in avatars)
                {
                    Host.AvatarMeshCache.TryAdd(avatar, mesh);
                    Host.AvatarMeshesCache.AddUnique(avatar, mesh, ReferenceEquals);
                }
            }
        }

        return avatars;
    }

    public List<PreviewCandidateItem> BuildAvatarPreviewCandidates(Avatar avatar, Mesh? preferredMesh = null, string? preferredMeshId = null)
    {
        var candidates = new List<PreviewCandidateItem>();
        var seenMeshIds = new HashSet<string>(StringComparer.Ordinal);
        var seenModelGroupIds = new HashSet<string>(StringComparer.Ordinal);
        var avatarId = MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatar);

        void AddModelGroup(
            ModelGroupInfo group,
            IReadOnlyList<ModelGroupMeshInfo> groupMeshes,
            string source,
            IReadOnlyList<Mesh>? resolvedMeshes = null)
        {
            if (string.IsNullOrWhiteSpace(group.GroupId) || !seenModelGroupIds.Add(group.GroupId))
            {
                return;
            }

            var dedupedMeshes = MeshPreviewModelGroupService.DeduplicateModelGroupMeshInfos(groupMeshes);
            var representative = MeshPreviewModelGroupService.SelectRepresentativeModelGroupMesh(dedupedMeshes);
            if (representative == null)
            {
                return;
            }

            var meshIds = dedupedMeshes
                .Select(mesh => mesh.MeshAssetId)
                .Where(meshId => !string.IsNullOrWhiteSpace(meshId))
                .ToArray();
            var displayName = !string.IsNullOrWhiteSpace(group.GroupName)
                ? group.GroupName
                : !string.IsNullOrWhiteSpace(group.RootGameObjectName)
                    ? group.RootGameObjectName
                    : _services.Coordinator.GetPreviewHandleName(representative.MeshAssetId, "Model");
            var representativeName = !string.IsNullOrWhiteSpace(representative.MeshName)
                ? representative.MeshName
                : _services.Coordinator.GetPreviewHandleName(representative.MeshAssetId, "Mesh");
            var pathId = representative.MeshPathId != 0
                ? representative.MeshPathId.ToString(CultureInfo.InvariantCulture)
                : Host.AssetsManager.ProjectIndex.GetHandle(representative.MeshAssetId)?.PathID.ToString(CultureInfo.InvariantCulture) ?? "?";

            seenMeshIds.Add(representative.MeshAssetId);
            candidates.Add(new PreviewCandidateItem
            {
                Avatar = avatar,
                Mesh = resolvedMeshes?.FirstOrDefault(m => string.Equals(MeshPreviewGeometryHelpers.GetPreviewObjectKey(m), representative.MeshAssetId, StringComparison.Ordinal)),
                MeshId = representative.MeshAssetId,
                AvatarId = avatarId,
                ModelGroupId = group.GroupId,
                ModelGroupName = displayName,
                ModelGroupKind = group.GroupKind,
                ModelGroupMeshIds = meshIds,
                ModelGroupMeshInfos = dedupedMeshes.ToArray(),
                ModelGroupMeshes = resolvedMeshes ?? Array.Empty<Mesh>(),
                ModelGroupTransforms = dedupedMeshes.Select(mesh => mesh.TransformMatrix).ToArray(),
                ModelGroupMeshCount = meshIds.Length,
                ModelGroupConfidence = group.Confidence,
                Label = $"{source}: {displayName} ({meshIds.Length:N0} parts) -> {representativeName} (Mesh PathID: {pathId})"
            });
        }

        void AddMesh(Mesh? mesh, string? meshId, string source, string? name = null)
        {
            meshId = !string.IsNullOrWhiteSpace(meshId) ? meshId : MeshPreviewGeometryHelpers.GetPreviewObjectKey(mesh);
            if (string.IsNullOrWhiteSpace(meshId) || !seenMeshIds.Add(meshId))
            {
                return;
            }

            var displayName = !string.IsNullOrWhiteSpace(name)
                ? name!
                : !string.IsNullOrWhiteSpace(mesh?.m_Name)
                    ? mesh!.m_Name
                    : _services.Coordinator.GetPreviewHandleName(meshId, "Mesh");

            candidates.Add(new PreviewCandidateItem
            {
                Avatar = avatar,
                Mesh = mesh,
                MeshId = meshId,
                Label = $"{source}: {displayName} (Mesh PathID: {mesh?.m_PathID.ToString(CultureInfo.InvariantCulture) ?? Host.AssetsManager.ProjectIndex.GetHandle(meshId)?.PathID.ToString(CultureInfo.InvariantCulture) ?? "?"})"
            });
        }

        AddMesh(preferredMesh, preferredMeshId, "Selected");

        if (!string.IsNullOrWhiteSpace(avatarId))
        {
            foreach (var group in _services.ModelGroup.LoadModelGroupsByAvatarIdsForPreview(new[] { avatarId }).GetValueOrDefault(avatarId) ?? new List<ModelGroupInfo>())
            {
                AddModelGroup(group, _services.ModelGroup.LoadModelGroupMeshesForPreview(group.GroupId), "Model group");
            }
        }

        if (seenModelGroupIds.Count == 0)
        {
            foreach (var eagerGroup in _services.ModelGroup.BuildEagerAvatarModelGroups(avatar))
            {
                AddModelGroup(eagerGroup.Group, eagerGroup.Meshes, "Model group", eagerGroup.ResolvedMeshes);
            }
        }

        Mesh? cachedMesh = null;
        List<Mesh>? cachedMeshes = null;
        lock (Host.PreviewCacheLock)
        {
            if (Host.AvatarMeshCache != null)
            {
                Host.AvatarMeshCache.TryGetValue(avatar, out cachedMesh);
            }

            if (Host.AvatarMeshesCache != null && Host.AvatarMeshesCache.TryGetValue(avatar, out var foundMeshes))
            {
                cachedMeshes = new List<Mesh>(foundMeshes);
            }
        }

        if (cachedMesh != null)
        {
            AddMesh(cachedMesh, null, "Loaded");
        }

        if (cachedMeshes != null)
        {
            foreach (var mesh in cachedMeshes)
            {
                AddMesh(mesh, null, "Loaded");
            }
        }

        foreach (var meshId in LoadAvatarMeshAssetIdsForPreview(avatar))
        {
            AddMesh(null, meshId, "Cached relation", _services.Coordinator.GetPreviewHandleName(meshId, "Mesh"));
        }

        if (candidates.Count == 0 && !Host.AssetsManager.LazyLoading)
        {
            foreach (var mesh in FindMeshesForAvatar(avatar))
            {
                AddMesh(mesh, null, "Loaded");
            }
        }

        return candidates;
    }

    public Mesh? SelectAvatarPreviewMesh(IReadOnlyList<PreviewCandidateItem> candidates, Mesh? preferredMesh, string? preferredMeshId)
    {
        if (preferredMesh != null)
        {
            return preferredMesh;
        }

        if (!string.IsNullOrWhiteSpace(preferredMeshId))
        {
            return _services.Coordinator.ResolveMeshPreviewCandidate(preferredMeshId);
        }

        var loadedCandidate = candidates.FirstOrDefault(x => x.Mesh != null);
        if (loadedCandidate?.Mesh != null)
        {
            return loadedCandidate.Mesh;
        }

        var idCandidate = candidates.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.MeshId));
        if (idCandidate != null)
        {
            var mesh = _services.Coordinator.ResolveMeshPreviewCandidate(idCandidate.MeshId);
            if (mesh != null)
            {
                return mesh;
            }
        }

        return null;
    }

    public void PreviewAvatar(
        Avatar avatar,
        Mesh? preferredMesh = null,
        string? preferredMeshId = null,
        PreviewCandidateItem? selectedCandidateOverride = null,
        bool rebuildCandidateControls = true,
        IReadOnlyList<PreviewCandidateItem>? preparedCandidates = null)
    {
        QueueAvatarPreviewCandidateBuild(
            avatar,
            preferredMesh,
            preferredMeshId,
            selectedCandidateOverride,
            preparedCandidates);
    }

    public void QueueAvatarPreviewCandidateBuild(
        Avatar avatar,
        Mesh? preferredMesh,
        string? preferredMeshId,
        PreviewCandidateItem? selectedCandidateOverride,
        IReadOnlyList<PreviewCandidateItem>? preparedCandidates = null)
    {
        var token = Host.PreviewSession.AnimationCoordinator.BeginNewRequest(out var requestId);
        var previewId = Host.TexturePreviewIdCounter;
        var selectedAsset = Host.SelectedAssetListItem;
        var densityPercent = Host.GetPreviewMeshDensityPercent();
        var boneScale = Host.GetAvatarBoneScale();
        var includeInfo = Host.DisplayInfoEnabled;
        var showFullModelGroup = Host.MeshPreview.ShowFullModelGroup;
        Host.StatusStripUpdate("Loading avatar relations & preparing rig...");

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var candidates = ResolveAvatarPreviewCandidates(
                    avatar,
                    preferredMesh,
                    preferredMeshId,
                    selectedCandidateOverride,
                    preparedCandidates,
                    out var activeCandidate);
                token.ThrowIfCancellationRequested();

                var explicitSingleMeshRequested = selectedCandidateOverride != null && !selectedCandidateOverride.IsModelGroup;
                var initialMesh = SelectAvatarPreviewMesh(candidates, preferredMesh, preferredMeshId);
                token.ThrowIfCancellationRequested();

                initialMesh?.EnsureProcessed();
                if (initialMesh != null)
                {
                    CacheAvatarMeshRelation(avatar, initialMesh);
                }

                var preparedGl = PrepareAvatarPreviewGlPayload(
                    avatar,
                    initialMesh,
                    activeCandidate,
                    showFullModelGroup,
                    explicitSingleMeshRequested,
                    densityPercent,
                    boneScale,
                    token,
                    out var avatarMesh,
                    out var glInfo,
                    out var materialParts,
                    out var boneJointCount,
                    out var availableGroupPartCount);

                if (preparedGl != null && glInfo != null)
                {
                    var depAssets = new List<AssetStudio.Object?> { avatar, avatarMesh };
                    foreach (var pMesh in glInfo.CompositePartMeshes)
                    {
                        depAssets.Add(pMesh);
                    }
                    _services.Coordinator.SetActivePreviewDependencyFiles(depAssets.ToArray());
                }

                var infoText = includeInfo && preparedGl != null && glInfo != null
                    ? BuildAvatarPreviewInfoText(avatar, candidates, avatarMesh, glInfo.PartCount, boneJointCount)
                    : string.Empty;

                Host.PostToUi(() =>
                {
                    if (token.IsCancellationRequested
                        || !Host.PreviewSession.AnimationCoordinator.IsCurrent(requestId)
                        || previewId != Host.TexturePreviewIdCounter
                        || !ReferenceEquals(Host.SelectedAssetListItem, selectedAsset))
                    {
                        return;
                    }

                    ApplyPreparedAvatarPreviewOnUI(
                        avatar,
                        avatarMesh,
                        candidates,
                        activeCandidate,
                        preparedGl,
                        glInfo,
                        materialParts,
                        boneJointCount,
                        availableGroupPartCount,
                        infoText);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Host.LogError($"Avatar relation query failed for {avatar.m_Name}: {ex}");
                Host.PostToUi(() =>
                {
                    if (!token.IsCancellationRequested
                        && Host.PreviewSession.AnimationCoordinator.IsCurrent(requestId)
                        && previewId == Host.TexturePreviewIdCounter
                        && ReferenceEquals(Host.SelectedAssetListItem, selectedAsset))
                    {
                        ApplyPreparedAvatarPreviewOnUI(
                            avatar,
                            preferredMesh,
                            Array.Empty<PreviewCandidateItem>(),
                            selectedCandidateOverride,
                            null,
                            null,
                            null,
                            0,
                            0,
                            string.Empty);
                    }
                });
            }
        }, token);
    }

    private List<PreviewCandidateItem> ResolveAvatarPreviewCandidates(
        Avatar avatar,
        Mesh? preferredMesh,
        string? preferredMeshId,
        PreviewCandidateItem? selectedCandidateOverride,
        IReadOnlyList<PreviewCandidateItem>? preparedCandidates,
        out PreviewCandidateItem? activeCandidate)
    {
        List<PreviewCandidateItem> candidates;
        if (preparedCandidates != null)
        {
            candidates = preparedCandidates.ToList();
            if (selectedCandidateOverride != null)
            {
                var replacementIndex = candidates.FindIndex(x => MatchesCandidateOverride(x, selectedCandidateOverride));
                if (replacementIndex >= 0)
                {
                    candidates[replacementIndex] = selectedCandidateOverride;
                }
                else
                {
                    candidates.Insert(0, selectedCandidateOverride);
                }
            }
        }
        else
        {
            candidates = BuildAvatarPreviewCandidates(avatar, preferredMesh, preferredMeshId);
        }

        activeCandidate = selectedCandidateOverride != null
            ? candidates.FirstOrDefault(x => MatchesCandidateOverride(x, selectedCandidateOverride)) ?? selectedCandidateOverride
            : candidates.FirstOrDefault(x => x.IsModelGroup) ?? candidates.FirstOrDefault();

        return candidates;
    }

    private static bool MatchesCandidateOverride(PreviewCandidateItem candidate, PreviewCandidateItem selectedOverride)
    {
        return (!string.IsNullOrWhiteSpace(selectedOverride.ModelGroupId)
                && string.Equals(candidate.ModelGroupId, selectedOverride.ModelGroupId, StringComparison.Ordinal))
            || (!selectedOverride.IsModelGroup
                && !candidate.IsModelGroup
                && !string.IsNullOrWhiteSpace(selectedOverride.MeshId)
                && string.Equals(candidate.MeshId, selectedOverride.MeshId, StringComparison.Ordinal))
            || (!selectedOverride.IsModelGroup
                && !candidate.IsModelGroup
                && MeshPreviewGeometryHelpers.AreSamePreviewObject(candidate.Mesh, selectedOverride.Mesh));
    }

    private object? PrepareAvatarPreviewGlPayload(
        Avatar avatar,
        Mesh? initialMesh,
        PreviewCandidateItem? activeCandidate,
        bool showFullModelGroup,
        bool explicitSingleMeshRequested,
        float densityPercent,
        float boneScale,
        CancellationToken token,
        out Mesh? resolvedMesh,
        out PreparedAvatarGlInfo? glInfo,
        out List<CompositePreviewMaterialPart>? materialParts,
        out int boneJointCount,
        out int availableGroupPartCount)
    {
        resolvedMesh = initialMesh;
        object? preparedGl = null;
        glInfo = null;
        materialParts = null;
        boneJointCount = 0;
        availableGroupPartCount = 0;

        var avatarSkeletonKey = MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatar);
        var defaultSkeleton = Host.MeshPreview.RigCache.GetOrAddSkeleton(
            avatarSkeletonKey,
            () => MeshPreviewSkeletonBuilder.TryBuildAvatarSkeletonFromDefaultPose(avatar, out var builtSkeleton)
                ? builtSkeleton
                : null,
            out _);

        if (defaultSkeleton != null)
        {
            token.ThrowIfCancellationRequested();
            var includeAllParts = showFullModelGroup && !explicitSingleMeshRequested;
            var partSpecs = _services.ModelGroup.BuildCompositeAvatarPartSpecsForCandidate(
                avatar,
                defaultSkeleton,
                activeCandidate,
                resolvedMesh,
                includeAllParts,
                token,
                out var primaryPartMesh,
                out availableGroupPartCount);

            if (primaryPartMesh != null)
            {
                resolvedMesh = primaryPartMesh;
                CacheAvatarMeshRelation(avatar, resolvedMesh);
            }

            token.ThrowIfCancellationRequested();
            if (partSpecs.Count > 0)
            {
                var useCompositePipeline = partSpecs.Count > 1
                    || !partSpecs[0].IsSkinned
                    || defaultSkeleton.RestWorldMatrices.Length > 0;
                if (useCompositePipeline)
                {
                    preparedGl = Host.AvatarGlFactory.PrepareCompositeStaticAvatarGlData(
                        partSpecs,
                        defaultSkeleton.RestWorldPositions,
                        defaultSkeleton.RestWorldMatrices,
                        defaultSkeleton.ParentIndices,
                        defaultSkeleton.NodeNames,
                        densityPercent,
                        boneScale);
                    boneJointCount = defaultSkeleton.NodeCount;
                    materialParts = _services.ModelGroup.BuildCompositeMaterialPartsFromGlData(preparedGl, resolvedMesh);
                }
            }
            else if (defaultSkeleton.NodeCount >= 2)
            {
                preparedGl = Host.AvatarGlFactory.PrepareSkeletonOnlyAvatarGlData(
                    defaultSkeleton.RestWorldPositions,
                    defaultSkeleton.ParentIndices,
                    defaultSkeleton.NodeNames,
                    boneScale);
                boneJointCount = defaultSkeleton.NodeCount;
            }
        }

        if (preparedGl == null && resolvedMesh != null)
        {
            preparedGl = TryBuildAvatarStaticGlFallback(
                avatar,
                resolvedMesh,
                densityPercent,
                boneScale,
                token,
                out boneJointCount,
                out materialParts);
        }

        if (preparedGl != null)
        {
            glInfo = Host.AvatarGlFactory.InspectGlData(preparedGl, resolvedMesh);
        }

        return preparedGl;
    }

    private object? TryBuildAvatarStaticGlFallback(
        Avatar avatar,
        Mesh avatarMesh,
        float densityPercent,
        float boneScale,
        CancellationToken token,
        out int boneJointCount,
        out List<CompositePreviewMaterialPart>? materialParts)
    {
        boneJointCount = 0;
        materialParts = null;

        global::OpenTK.Mathematics.Vector3[]? bonePositions = null;
        int[]? parentIndices = null;
        string[]? boneNames = null;

        var skinnedRenderer = FindSkinnedRendererForAvatarMesh(avatar, avatarMesh);
        if (skinnedRenderer == null && !Host.CanUseLazySemanticRelationCache(Host.GetCurrentCacheFolderPath()))
        {
            _services.Dependencies.EnsureMeshPreviewDependenciesLoaded(avatarMesh);
            skinnedRenderer = FindSkinnedRendererForAvatarMesh(avatar, avatarMesh);
        }

        if (skinnedRenderer != null
            && TryBuildSkeletonFromSkinnedRenderer(
                avatar,
                avatarMesh,
                skinnedRenderer,
                out var rendererBonePositions,
                out var rendererParentIndices,
                out var rendererBoneNames))
        {
            bonePositions = rendererBonePositions;
            parentIndices = rendererParentIndices;
            boneNames = rendererBoneNames;
        }

        if (bonePositions == null
            && MeshPreviewSkeletonBuilder.TryBuildAvatarMeshSkeleton(avatar, avatarMesh, out var avatarSkeleton))
        {
            bonePositions = avatarSkeleton.RestBonePositions;
            parentIndices = avatarSkeleton.MeshParentIndices;
            boneNames = avatarSkeleton.MeshBoneNames;
        }

        token.ThrowIfCancellationRequested();
        if (bonePositions == null || parentIndices == null)
        {
            return null;
        }

        var preparedGl = Host.AvatarGlFactory.PrepareStaticAvatarGlData(
            avatarMesh,
            bonePositions,
            parentIndices,
            boneNames,
            densityPercent,
            boneScale);
        boneJointCount = bonePositions.Length;
        materialParts = _services.ModelGroup.BuildCompositeMaterialPartsFromGlData(preparedGl, avatarMesh);
        return preparedGl;
    }

    private void ApplyPreparedAvatarPreviewOnUI(
        Avatar avatar,
        Mesh? avatarMesh,
        IReadOnlyList<PreviewCandidateItem> avatarCandidates,
        PreviewCandidateItem? selectedCandidateOverride,
        object? preparedGl,
        PreparedAvatarGlInfo? glInfo,
        IReadOnlyList<CompositePreviewMaterialPart>? materialParts,
        int boneJointCount,
        int availableGroupPartCount,
        string infoText)
    {
        Host.CurrentPreviewAvatar = avatar;
        Host.CurrentPreviewMesh = avatarMesh;
        Host.PreviewSession.ActivateSurface(
            PreviewSurfaceKind.Avatar,
            Host.SelectedAssetItem,
            metadataSummary: infoText,
            isLoading: false);
        Host.MeshPreview.SetMeshAndRigSummary(
            meshSummary: null,
            rigSummary: infoText,
            meshName: avatarMesh?.m_Name,
            avatarName: avatar.m_Name);

        var selectedMeshId = MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatarMesh);
        var selectedCandidate = selectedCandidateOverride == null
            ? null
            : avatarCandidates.FirstOrDefault(x =>
                (!string.IsNullOrWhiteSpace(selectedCandidateOverride.ModelGroupId)
                    && string.Equals(x.ModelGroupId, selectedCandidateOverride.ModelGroupId, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(selectedCandidateOverride.MeshId)
                    && string.Equals(x.MeshId, selectedCandidateOverride.MeshId, StringComparison.Ordinal))
                || MeshPreviewGeometryHelpers.AreSamePreviewObject(x.Mesh, selectedCandidateOverride.Mesh));
        selectedCandidate ??= avatarCandidates.FirstOrDefault(x =>
            MeshPreviewGeometryHelpers.AreSamePreviewObject(x.Mesh, avatarMesh)
            || (!string.IsNullOrWhiteSpace(x.MeshId)
                && !string.IsNullOrWhiteSpace(selectedMeshId)
                && string.Equals(x.MeshId, selectedMeshId, StringComparison.Ordinal)));

        Host.BuildPreviewCandidateControls(avatarCandidates, selectedCandidate, "Avatar Mesh");
        _services.ModelGroup.UpdateModelGroupToggleContext(avatarCandidates, selectedCandidate, availableGroupPartCount);

        if (preparedGl != null && glInfo != null && Host.IsViewportAvailable)
        {
            Host.ClearMeshMaterialControls();
            Host.ApplyPreparedAvatarPreview(preparedGl);
            Host.SetViewportVisible(true);
            Host.ShowPreviewGeometryControls(showBoneControls: true);
            Host.FocusViewport();
            if (materialParts != null && materialParts.Count > 0)
            {
                _services.Coordinator.QueueLoadMaterialsForUnifiedMeshPreviewAsync(
                    materialParts,
                    avatarMesh,
                    Host.TexturePreviewIdCounter,
                    Host.SelectedAssetItem);
            }
            else if (avatarMesh != null)
            {
                _services.Coordinator.QueueLoadMaterialsForUnifiedMeshPreviewAsync(
                    avatarMesh,
                    Host.TexturePreviewIdCounter,
                    Host.SelectedAssetItem);
            }

            Host.HideTextPreviewFallback();
            Host.SetPreviewLabelVisible(false);
            var statusSummary = glInfo.IsSkeletonOnly
                ? $"OpenGL Avatar Preview | Skeleton only ({avatar.m_Name}) | Skeleton Joints: {boneJointCount}"
                : glInfo.PartCount > 1
                    ? $"OpenGL Avatar Preview | Full Object ({glInfo.PartCount:N0} parts) | Primary: {avatarMesh?.m_Name} | Skeleton Joints: {boneJointCount}"
                    : $"OpenGL Avatar Preview | Mesh: {avatarMesh?.m_Name} | Related meshes: {avatarCandidates.Count} | Skeleton Joints: {boneJointCount}";
            Host.StatusStripUpdate(statusSummary);
            return;
        }

        if (Host.IsViewportAvailable)
        {
            Host.SetViewportVisible(false);
        }

        var fallbackReport = BuildAvatarFallbackTextReport(avatar, avatarCandidates);
        Host.PreviewSession.ShowTextPreview(fallbackReport, PreviewSurfaceKind.Avatar, Host.SelectedAssetItem);
        Host.MeshPreview.RigSummaryText = fallbackReport;
        Host.ShowTextPreviewFallback(fallbackReport);
        Host.SetPreviewLabelVisible(false);
    }

    private static string BuildAvatarFallbackTextReport(
        Avatar avatar,
        IReadOnlyList<PreviewCandidateItem> avatarCandidates)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=========================================");
        sb.AppendLine($"AVATAR: {avatar.m_Name}");
        sb.AppendLine("=========================================");
        sb.AppendLine();
        sb.AppendLine($"Avatar Size: {avatar.m_AvatarSize} bytes");
        sb.AppendLine();
        if (avatarCandidates.Count > 0)
        {
            sb.AppendLine($"Related Meshes ({avatarCandidates.Count}):");
            foreach (var candidate in avatarCandidates.Take(50))
            {
                sb.AppendLine($"  - {candidate.Label}");
            }

            if (avatarCandidates.Count > 50)
            {
                sb.AppendLine($"  ... {avatarCandidates.Count - 50} more");
            }

            sb.AppendLine();
        }

        if (avatar.m_Avatar?.m_AvatarSkeleton?.m_Node != null)
        {
            sb.AppendLine("Skeleton Nodes Hierarchy:");
            var skeleton = avatar.m_Avatar.m_AvatarSkeleton;
            for (int i = 0; i < skeleton.m_Node.Length; i++)
            {
                var node = skeleton.m_Node[i];
                string name = "Unknown";
                if (skeleton.m_ID != null && i < skeleton.m_ID.Length)
                {
                    name = avatar.FindBonePath(skeleton.m_ID[i]);
                    if (string.IsNullOrEmpty(name))
                    {
                        name = $"Hash_{skeleton.m_ID[i]}";
                    }
                }
                sb.AppendLine($"  [{i}] Node: \"{name}\" (Parent ID: {node.m_ParentId}, Axes ID: {node.m_AxesId})");
            }
        }
        else
        {
            sb.AppendLine("Skeleton nodes are not defined or parsed.");
        }

        return sb.ToString();
    }

    private static string BuildAvatarPreviewInfoText(
        Avatar avatar,
        IReadOnlyList<PreviewCandidateItem> relatedMeshes,
        Mesh? selectedMesh,
        int renderedPartCount = 0,
        int skeletonJointCount = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Avatar: {avatar.m_Name} (PathID: {avatar.m_PathID})");
        sb.AppendLine(new string('=', 42));
        sb.AppendLine($"Avatar Size: {avatar.m_AvatarSize} bytes");
        if (skeletonJointCount > 0)
        {
            sb.AppendLine($"Skeleton Joints: {skeletonJointCount}");
        }

        if (renderedPartCount > 1)
        {
            sb.AppendLine($"Rendered Parts: {renderedPartCount}");
        }

        if (selectedMesh != null)
        {
            sb.AppendLine($"Preview Mesh: {selectedMesh.m_Name} (PathID: {selectedMesh.m_PathID})");
        }
        else if (renderedPartCount == 0 && skeletonJointCount > 0)
        {
            sb.AppendLine("Preview Mode: 3D Skeleton Only (no linked meshes resolved)");
        }

        sb.AppendLine($"Related Meshes ({relatedMeshes.Count}):");
        foreach (var candidate in relatedMeshes.Take(12))
        {
            sb.AppendLine($"- {candidate.Label}");
        }

        if (relatedMeshes.Count > 12)
        {
            sb.AppendLine($"... {relatedMeshes.Count - 12} more");
        }

        return sb.ToString();
    }
}
