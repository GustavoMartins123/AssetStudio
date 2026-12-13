using Avalonia.Threading;
using AssetStudio;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private List<AnimationClipTargetInfo> LoadAnimationClipTargetsForPreview(AnimationClip clip)
    {
        if (!assetsManager.LazyLoading || clip.assetsFile == null || currentScanResult == null)
        {
            return new List<AnimationClipTargetInfo>();
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return new List<AnimationClipTargetInfo>();
        }

        // Read directly via WAL without blocking on full connections_completed so lazy_backfill and partial caches work immediately.
        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        return _sqliteCache.LoadAnimationClipTargets(folderPath, signature, clipAssetId);
    }

    private Dictionary<string, List<ModelGroupMeshInfo>> LoadModelGroupMeshesByGroupIdsForPreview(IReadOnlyList<string> groupIds)
    {
        if (!assetsManager.LazyLoading || currentScanResult == null || groupIds.Count == 0)
        {
            return new Dictionary<string, List<ModelGroupMeshInfo>>(StringComparer.Ordinal);
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return new Dictionary<string, List<ModelGroupMeshInfo>>(StringComparer.Ordinal);
        }

        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        return _sqliteCache.LoadModelGroupMeshesByGroupIds(folderPath, signature, groupIds);
    }

    private List<string> LoadAnimationClipAvatarAssetIdsForPreview(AnimationClip clip)
    {
        if (!assetsManager.LazyLoading || clip.assetsFile == null || currentScanResult == null)
        {
            return new List<string>();
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (!CanUseLazySemanticRelationCache(folderPath))
        {
            return new List<string>();
        }

        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        return _sqliteCache.LoadAnimationClipAvatarAssetIds(folderPath, signature, clipAssetId);
    }

    private List<string> LoadAnimationClipMeshAssetIdsForPreview(AnimationClip clip)
    {
        if (!assetsManager.LazyLoading || clip.assetsFile == null || currentScanResult == null)
        {
            return new List<string>();
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (!CanUseLazySemanticRelationCache(folderPath))
        {
            return new List<string>();
        }

        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        return _sqliteCache.LoadAnimationClipMeshAssetIds(folderPath, signature, clipAssetId);
    }

    private List<PreviewCandidateItem> BuildAnimationClipPreviewCandidates(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId = null,
        string? preferredMeshId = null,
        Avatar? currentAvatarSnapshot = null,
        Mesh? currentMeshSnapshot = null,
        CancellationToken cancellationToken = default)
    {
        var candidates = new List<PreviewCandidateItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var activePreviewAvatar = currentAvatarSnapshot ?? currentPreviewAvatar;
        var activePreviewMesh = currentMeshSnapshot ?? currentPreviewMesh;

        void AddCandidate(
            Avatar? avatar,
            Mesh? mesh,
            string? avatarId,
            string? meshId,
            string source,
            string? avatarName = null,
            string? meshName = null,
            string? modelGroupId = null,
            string? modelGroupName = null,
            IReadOnlyList<string>? modelGroupMeshIds = null,
            IReadOnlyList<ModelGroupMeshInfo>? modelGroupMeshInfos = null,
            int modelGroupConfidence = 0,
            bool isCurrentPreviewFallback = false)
        {
            avatarId = !string.IsNullOrWhiteSpace(avatarId) ? avatarId : GetPreviewObjectKey(avatar);
            meshId = !string.IsNullOrWhiteSpace(meshId) ? meshId : GetPreviewObjectKey(mesh);
            if (avatar == null
                && mesh == null
                && string.IsNullOrWhiteSpace(avatarId)
                && string.IsNullOrWhiteSpace(meshId)
                && string.IsNullOrWhiteSpace(modelGroupId))
            {
                return;
            }

            var key = !string.IsNullOrWhiteSpace(modelGroupId)
                ? $"group:{modelGroupId}|{avatarId}|{meshId}"
                : $"{avatarId}|{meshId}";
            if (!seen.Add(key))
            {
                return;
            }

            avatarName = !string.IsNullOrWhiteSpace(avatarName)
                ? avatarName
                : !string.IsNullOrWhiteSpace(avatar?.m_Name)
                    ? avatar!.m_Name
                    : !string.IsNullOrWhiteSpace(avatarId)
                        ? GetPreviewHandleName(avatarId!, "Avatar")
                        : string.Empty;
            meshName = !string.IsNullOrWhiteSpace(meshName)
                ? meshName
                : !string.IsNullOrWhiteSpace(mesh?.m_Name)
                    ? mesh!.m_Name
                    : !string.IsNullOrWhiteSpace(meshId)
                        ? GetPreviewHandleName(meshId!, "Mesh")
                        : string.Empty;

            var modelGroupPartCount = modelGroupMeshIds?.Count ?? 0;
            var label = !string.IsNullOrWhiteSpace(modelGroupId)
                ? $"{source}: {(!string.IsNullOrWhiteSpace(modelGroupName) ? modelGroupName : "Model")} ({modelGroupPartCount:N0} parts)"
                : !string.IsNullOrWhiteSpace(avatarName) && !string.IsNullOrWhiteSpace(meshName)
                    ? $"{source}: {avatarName} -> {meshName}"
                    : !string.IsNullOrWhiteSpace(avatarName)
                        ? $"{source}: {avatarName}"
                        : $"{source}: {meshName}";

            if (!string.IsNullOrWhiteSpace(modelGroupId) && !string.IsNullOrWhiteSpace(meshName))
            {
                label += $" -> {meshName}";
            }

            if (mesh != null)
            {
                label += $" (Mesh PathID: {mesh.m_PathID})";
            }
            else if (!string.IsNullOrWhiteSpace(meshId))
            {
                label += $" (Mesh PathID: {assetsManager.ProjectIndex.GetHandle(meshId!)?.PathID.ToString(CultureInfo.InvariantCulture) ?? "?"})";
            }
            else if (avatar != null)
            {
                label += $" (Avatar PathID: {avatar.m_PathID})";
            }
            else if (!string.IsNullOrWhiteSpace(avatarId))
            {
                label += $" (Avatar PathID: {assetsManager.ProjectIndex.GetHandle(avatarId!)?.PathID.ToString(CultureInfo.InvariantCulture) ?? "?"})";
            }

            candidates.Add(new PreviewCandidateItem
            {
                AnimationClip = clip,
                Avatar = avatar,
                Mesh = mesh,
                AvatarId = avatarId ?? string.Empty,
                MeshId = meshId ?? string.Empty,
                ModelGroupId = modelGroupId ?? string.Empty,
                ModelGroupName = modelGroupName ?? string.Empty,
                ModelGroupMeshIds = modelGroupMeshIds ?? Array.Empty<string>(),
                ModelGroupMeshInfos = modelGroupMeshInfos ?? Array.Empty<ModelGroupMeshInfo>(),
                ModelGroupTransforms = modelGroupMeshInfos?.Select(mesh => mesh.TransformMatrix).ToArray() ?? Array.Empty<float[]?>(),
                ModelGroupMeshCount = modelGroupMeshIds?.Count ?? 0,
                ModelGroupConfidence = modelGroupConfidence,
                IsCurrentPreviewFallback = isCurrentPreviewFallback,
                Label = label
            });
        }

        if (preferredAvatar != null
            || preferredMesh != null
            || !string.IsNullOrWhiteSpace(preferredAvatarId)
            || !string.IsNullOrWhiteSpace(preferredMeshId))
        {
            AddCandidate(preferredAvatar, preferredMesh, preferredAvatarId, preferredMeshId, "Selected");
        }

        var isCurrentAvatarCompatible = activePreviewAvatar != null
            && IsAnimationClipCompatibleWithAvatar(clip, activePreviewAvatar);
        var isCurrentMeshCompatible = activePreviewMesh != null
            && (isCurrentAvatarCompatible
                || (activePreviewAvatar == null && IsAnimationClipCompatibleWithMesh(clip, activePreviewMesh)));

        if (activePreviewMesh != null && isCurrentMeshCompatible)
        {
            AddCandidate(
                activePreviewAvatar,
                activePreviewMesh,
                null,
                null,
                activePreviewAvatar != null ? "Current" : "Current mesh",
                isCurrentPreviewFallback: true);
        }

        if (activePreviewAvatar != null && isCurrentAvatarCompatible)
        {
            var addedCurrentMesh = false;
            List<Mesh>? currentMeshes = null;
            Mesh? cachedMesh = null;
            lock (previewCacheLock)
            {
                if (avatarMeshesCache != null && avatarMeshesCache.TryGetValue(activePreviewAvatar, out var foundMeshes))
                {
                    currentMeshes = new List<Mesh>(foundMeshes);
                }

                if (avatarMeshCache != null)
                {
                    avatarMeshCache.TryGetValue(activePreviewAvatar, out cachedMesh);
                }
            }

            if (currentMeshes != null)
            {
                foreach (var mesh in currentMeshes)
                {
                    AddCandidate(activePreviewAvatar, mesh, null, null, "Current avatar", isCurrentPreviewFallback: true);
                    addedCurrentMesh = true;
                }
            }

            if (!addedCurrentMesh && cachedMesh != null)
            {
                AddCandidate(activePreviewAvatar, cachedMesh, null, null, "Current avatar", isCurrentPreviewFallback: true);
                addedCurrentMesh = true;
            }

            if (!addedCurrentMesh)
            {
                AddCandidate(activePreviewAvatar, null, null, null, "Current avatar", isCurrentPreviewFallback: true);
            }
        }

        if (assetsManager.LazyLoading)
        {
            var avatarIdsCoveredByMesh = new HashSet<string>(StringComparer.Ordinal);
            var avatarIdsCoveredByModelGroup = new HashSet<string>(StringComparer.Ordinal);
            var meshIdsCoveredByAvatar = new HashSet<string>(StringComparer.Ordinal);
            var meshIdsCoveredByModelGroup = new HashSet<string>(StringComparer.Ordinal);

            // Fast v15 pre-indexed single-query lookup from AnimationClipTargets + batched ModelGroupMeshes lookup.
            var preIndexedTargets = LoadAnimationClipTargetsForPreview(clip);
            var groupIdsToBatch = preIndexedTargets
                .Where(t => !string.IsNullOrWhiteSpace(t.ModelGroupId))
                .Select(t => t.ModelGroupId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var batchedGroupMeshes = groupIdsToBatch.Count > 0
                ? LoadModelGroupMeshesByGroupIdsForPreview(groupIdsToBatch)
                : new Dictionary<string, List<ModelGroupMeshInfo>>(StringComparer.Ordinal);

            var hasCompletePreIndexedTarget = false;
            var addedClipLinkedCandidate = false;
            var preIndexedAvatarsMissingModelGroup = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in preIndexedTargets)
            {
                if (!string.IsNullOrWhiteSpace(target.ModelGroupId))
                {
                    batchedGroupMeshes.TryGetValue(target.ModelGroupId, out var groupMeshes);
                    groupMeshes ??= new List<ModelGroupMeshInfo>();
                    var representative = SelectRepresentativeModelGroupMesh(groupMeshes);
                    var repMeshId = representative?.MeshAssetId ?? target.MeshAssetId;
                    if (!string.IsNullOrWhiteSpace(repMeshId))
                    {
                        var meshIds = groupMeshes
                            .Select(mesh => mesh.MeshAssetId)
                            .Where(id => !string.IsNullOrWhiteSpace(id))
                            .ToArray();
                        foreach (var meshId in meshIds)
                        {
                            meshIdsCoveredByModelGroup.Add(meshId);
                        }

                        if (!string.IsNullOrWhiteSpace(target.AvatarAssetId))
                        {
                            avatarIdsCoveredByModelGroup.Add(target.AvatarAssetId);
                            avatarIdsCoveredByMesh.Add(target.AvatarAssetId);
                            meshIdsCoveredByAvatar.Add(repMeshId);
                        }

                        var groupName = !string.IsNullOrWhiteSpace(target.ModelGroupName)
                            ? target.ModelGroupName
                            : GetPreviewHandleName(repMeshId, "Model");
                        var meshName = !string.IsNullOrWhiteSpace(representative?.MeshName)
                            ? representative!.MeshName
                            : !string.IsNullOrWhiteSpace(target.MeshName)
                                ? target.MeshName
                                : GetPreviewHandleName(repMeshId, "Mesh");
                        var avatarName = !string.IsNullOrWhiteSpace(target.AvatarName)
                            ? target.AvatarName
                            : !string.IsNullOrWhiteSpace(target.AvatarAssetId)
                                ? GetPreviewHandleName(target.AvatarAssetId, "Avatar")
                                : string.Empty;

                        AddCandidate(
                            null,
                            null,
                            target.AvatarAssetId,
                            repMeshId,
                            "Model group",
                            avatarName,
                            meshName,
                            target.ModelGroupId,
                            groupName,
                            meshIds,
                            groupMeshes,
                            target.ModelGroupConfidence);
                        addedClipLinkedCandidate = true;
                        hasCompletePreIndexedTarget = true;
                        continue;
                    }
                }

                if (string.IsNullOrWhiteSpace(target.AvatarAssetId) && string.IsNullOrWhiteSpace(target.MeshAssetId))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(target.AvatarAssetId)
                    && !avatarIdsCoveredByModelGroup.Contains(target.AvatarAssetId))
                {
                    preIndexedAvatarsMissingModelGroup.Add(target.AvatarAssetId);
                }

                var relationSource = target.RelationKind switch
                {
                    "BoneHashMatch" => "Bone match",
                    "Container" => "Container",
                    "LegacyAnimation" => "Legacy animation",
                    _ => !string.IsNullOrWhiteSpace(target.AvatarAssetId) ? "Avatar relation" : "Animator mesh"
                };

                if (!string.IsNullOrWhiteSpace(target.AvatarAssetId) && !string.IsNullOrWhiteSpace(target.MeshAssetId))
                {
                    avatarIdsCoveredByMesh.Add(target.AvatarAssetId);
                    meshIdsCoveredByAvatar.Add(target.MeshAssetId);
                    hasCompletePreIndexedTarget = true;
                }

                AddCandidate(
                    null,
                    null,
                    target.AvatarAssetId,
                    target.MeshAssetId,
                    relationSource,
                    !string.IsNullOrWhiteSpace(target.AvatarName) ? target.AvatarName : null,
                    !string.IsNullOrWhiteSpace(target.MeshName) ? target.MeshName : null);
                addedClipLinkedCandidate = true;
            }

            // Enrich pre-indexed Avatar targets that lacked ModelGroupId so AnimationClip preview & export use the full multi-part ModelGroup.
            if (preIndexedAvatarsMissingModelGroup.Count > 0)
            {
                var missingIds = preIndexedAvatarsMissingModelGroup.Where(id => !avatarIdsCoveredByModelGroup.Contains(id)).ToList();
                if (missingIds.Count > 0)
                {
                    var extraGroupsByAvatar = LoadModelGroupsByAvatarIdsForPreview(missingIds);
                    var extraGroupIds = extraGroupsByAvatar.Values
                        .SelectMany(list => list.Select(g => g.GroupId))
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    var extraGroupMeshes = extraGroupIds.Count > 0
                        ? LoadModelGroupMeshesByGroupIdsForPreview(extraGroupIds)
                        : new Dictionary<string, List<ModelGroupMeshInfo>>(StringComparer.Ordinal);

                    foreach (var avatarId in missingIds)
                    {
                        if (!extraGroupsByAvatar.TryGetValue(avatarId, out var groups) || groups.Count == 0)
                        {
                            continue;
                        }

                        foreach (var group in groups)
                        {
                            extraGroupMeshes.TryGetValue(group.GroupId, out var groupMeshes);
                            groupMeshes ??= new List<ModelGroupMeshInfo>();
                            var representative = SelectRepresentativeModelGroupMesh(groupMeshes);
                            if (representative == null)
                            {
                                continue;
                            }

                            var meshIds = groupMeshes
                                .Select(mesh => mesh.MeshAssetId)
                                .Where(meshId => !string.IsNullOrWhiteSpace(meshId))
                                .ToArray();
                            var groupName = !string.IsNullOrWhiteSpace(group.GroupName)
                                ? group.GroupName
                                : !string.IsNullOrWhiteSpace(group.RootGameObjectName)
                                    ? group.RootGameObjectName
                                    : GetPreviewHandleName(representative.MeshAssetId, "Model");
                            var meshName = !string.IsNullOrWhiteSpace(representative.MeshName)
                                ? representative.MeshName
                                : GetPreviewHandleName(representative.MeshAssetId, "Mesh");

                            AddCandidate(
                                null,
                                null,
                                avatarId,
                                representative.MeshAssetId,
                                "Model group",
                                GetPreviewHandleName(avatarId, "Avatar"),
                                meshName,
                                group.GroupId,
                                groupName,
                                meshIds,
                                groupMeshes,
                                group.Confidence);
                            avatarIdsCoveredByModelGroup.Add(avatarId);
                            addedClipLinkedCandidate = true;
                        }
                    }
                }
            }

            // Only run legacy multi-query fallback when AnimationClipTargets did not already provide a complete target.
            if (!hasCompletePreIndexedTarget && CanUseLazySemanticRelationCache(GetCurrentCacheFolderPath()))
            {
                var avatarIds = LoadAnimationClipAvatarAssetIdsForPreview(clip);
                var avatarMeshIdsByAvatarId = LoadAvatarMeshAssetIdsByAvatarIdsForPreview(avatarIds);
                var modelGroupsByAvatarId = LoadModelGroupsByAvatarIdsForPreview(avatarIds);

                var legacyGroupIds = modelGroupsByAvatarId.Values
                    .SelectMany(list => list.Select(g => g.GroupId))
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var legacyBatchedGroupMeshes = legacyGroupIds.Count > 0
                    ? LoadModelGroupMeshesByGroupIdsForPreview(legacyGroupIds)
                    : new Dictionary<string, List<ModelGroupMeshInfo>>(StringComparer.Ordinal);

                foreach (var avatarId in avatarIds)
                {
                    if (modelGroupsByAvatarId.TryGetValue(avatarId, out var modelGroups) && modelGroups.Count > 0)
                    {
                        foreach (var group in modelGroups)
                        {
                            legacyBatchedGroupMeshes.TryGetValue(group.GroupId, out var groupMeshes);
                            groupMeshes ??= new List<ModelGroupMeshInfo>();
                            var representative = SelectRepresentativeModelGroupMesh(groupMeshes);
                            if (representative == null)
                            {
                                continue;
                            }

                            var meshIds = groupMeshes
                                .Select(mesh => mesh.MeshAssetId)
                                .Where(meshId => !string.IsNullOrWhiteSpace(meshId))
                                .ToArray();
                            foreach (var meshId in meshIds)
                            {
                                meshIdsCoveredByModelGroup.Add(meshId);
                            }

                            avatarIdsCoveredByModelGroup.Add(avatarId);
                            avatarIdsCoveredByMesh.Add(avatarId);
                            meshIdsCoveredByAvatar.Add(representative.MeshAssetId);

                            var groupName = !string.IsNullOrWhiteSpace(group.GroupName)
                                ? group.GroupName
                                : !string.IsNullOrWhiteSpace(group.RootGameObjectName)
                                    ? group.RootGameObjectName
                                    : GetPreviewHandleName(representative.MeshAssetId, "Model");
                            var meshName = !string.IsNullOrWhiteSpace(representative.MeshName)
                                ? representative.MeshName
                                : GetPreviewHandleName(representative.MeshAssetId, "Mesh");

                            AddCandidate(
                                null,
                                null,
                                avatarId,
                                representative.MeshAssetId,
                                "Model group",
                                GetPreviewHandleName(avatarId, "Avatar"),
                                meshName,
                                group.GroupId,
                                groupName,
                                meshIds,
                                groupMeshes,
                                group.Confidence);
                            addedClipLinkedCandidate = true;
                        }

                        if (avatarIdsCoveredByModelGroup.Contains(avatarId))
                        {
                            continue;
                        }
                    }

                    if (avatarMeshIdsByAvatarId.TryGetValue(avatarId, out var avatarMeshIds) && avatarMeshIds.Count > 0)
                    {
                        foreach (var meshId in avatarMeshIds)
                        {
                            if (string.IsNullOrWhiteSpace(meshId))
                            {
                                continue;
                            }

                            meshIdsCoveredByAvatar.Add(meshId);
                            avatarIdsCoveredByMesh.Add(avatarId);
                            AddCandidate(
                                null,
                                null,
                                avatarId,
                                meshId,
                                "Avatar relation",
                                GetPreviewHandleName(avatarId, "Avatar"),
                                GetPreviewHandleName(meshId, "Mesh"));
                            addedClipLinkedCandidate = true;
                        }

                        continue;
                    }

                    AddCandidate(null, null, avatarId, null, "Avatar relation", GetPreviewHandleName(avatarId, "Avatar"));
                    addedClipLinkedCandidate = true;
                }

                foreach (var meshId in LoadAnimationClipMeshAssetIdsForPreview(clip))
                {
                    if (meshIdsCoveredByAvatar.Contains(meshId) || meshIdsCoveredByModelGroup.Contains(meshId))
                    {
                        continue;
                    }

                    AddCandidate(null, null, null, meshId, "Animator mesh", meshName: GetPreviewHandleName(meshId, "Mesh"));
                    addedClipLinkedCandidate = true;
                }
            }

            // On-demand local-file fallback when connections are not built yet or SQLite returned 0 usable targets.
            if (!addedClipLinkedCandidate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TryAddLocalFallbackAnimationClipCandidates(
                    clip,
                    (avatar, mesh, avatarId, meshId, source) =>
                    {
                        AddCandidate(avatar, mesh, avatarId, meshId, source);
                        if (!string.IsNullOrWhiteSpace(avatarId) && !string.IsNullOrWhiteSpace(meshId))
                        {
                            avatarIdsCoveredByMesh.Add(avatarId);
                            meshIdsCoveredByAvatar.Add(meshId);
                        }
                    },
                    cancellationToken);
            }

            if (meshIdsCoveredByAvatar.Count > 0)
            {
                candidates.RemoveAll(candidate =>
                    (string.IsNullOrWhiteSpace(candidate.AvatarId)
                        && candidate.Avatar == null
                        && !string.IsNullOrWhiteSpace(candidate.MeshId)
                        && (meshIdsCoveredByAvatar.Contains(candidate.MeshId)
                            || meshIdsCoveredByModelGroup.Contains(candidate.MeshId)))
                    || (!string.IsNullOrWhiteSpace(candidate.AvatarId)
                        && candidate.Mesh == null
                        && string.IsNullOrWhiteSpace(candidate.MeshId)
                        && avatarIdsCoveredByMesh.Contains(candidate.AvatarId))
                    || (!string.IsNullOrWhiteSpace(candidate.AvatarId)
                        && candidate.Mesh == null
                        && !string.IsNullOrWhiteSpace(candidate.MeshId)
                        && !candidate.IsModelGroup
                        && avatarIdsCoveredByModelGroup.Contains(candidate.AvatarId)
                        && meshIdsCoveredByModelGroup.Contains(candidate.MeshId)));
            }
        }
        else
        {
            foreach (var candidateAvatar in FindCandidateAvatarsForAnimationClip(clip))
            {
                var eagerGroups = BuildEagerAvatarModelGroups(candidateAvatar);
                if (eagerGroups.Count > 0)
                {
                    foreach (var eagerGroup in eagerGroups)
                    {
                        var rep = SelectRepresentativeModelGroupMesh(eagerGroup.Meshes);
                        var repMesh = rep != null
                            ? eagerGroup.ResolvedMeshes.FirstOrDefault(m => string.Equals(GetPreviewObjectKey(m), rep.MeshAssetId, StringComparison.Ordinal))
                            : eagerGroup.ResolvedMeshes.FirstOrDefault();
                        var meshIds = eagerGroup.Meshes
                            .Select(m => m.MeshAssetId)
                            .Where(id => !string.IsNullOrWhiteSpace(id))
                            .ToArray();
                        AddCandidate(
                            candidateAvatar,
                            repMesh,
                            GetPreviewObjectKey(candidateAvatar),
                            rep?.MeshAssetId ?? GetPreviewObjectKey(repMesh),
                            "Model group",
                            candidateAvatar.m_Name,
                            repMesh?.m_Name,
                            eagerGroup.Group.GroupId,
                            eagerGroup.Group.GroupName,
                            meshIds,
                            eagerGroup.Meshes,
                            eagerGroup.Group.Confidence);
                    }
                    continue;
                }

                var meshes = FindMeshesForAvatar(candidateAvatar);
                if (meshes.Count == 0)
                {
                    AddCandidate(candidateAvatar, null, null, null, "Avatar relation");
                    continue;
                }

                foreach (var mesh in meshes)
                {
                    AddCandidate(candidateAvatar, mesh, null, null, "Avatar relation");
                }
            }
        }

        return candidates;
    }

    private void TryAddLocalFallbackAnimationClipCandidates(
        AnimationClip clip,
        Action<Avatar?, Mesh?, string?, string?, string> addCandidate,
        CancellationToken cancellationToken = default)
    {
        var sourceFile = clip.assetsFile;
        if (sourceFile?.reader == null)
        {
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var clipId = GetPreviewObjectKey(clip);
            var backfill = new SemanticAssetRelations();
            var discoveredAny = false;
            var clipBindings = GetTransformBindingPathsBackground(clip);

            var matchedControllerPathIds = new HashSet<long>();
            var matchedControllerAssetIds = new HashSet<string>(StringComparer.Ordinal);
            var scoredAvatars = new List<(SerializedFile File, long PathId, string AvatarId, int Overlap, bool SameFile)>();
            var seenAvatarIds = new HashSet<string>(StringComparer.Ordinal);

            static string? FindFirstSubtreeMeshAssetIdEphemeral(
                SerializedFile file,
                FileReader reader,
                long rootGoPathId,
                CancellationToken token)
            {
                if (file?.ObjectInfoDic == null || rootGoPathId == 0)
                {
                    return null;
                }

                var rootGo = ReadEphemeralLocalObject<GameObject>(file, reader, rootGoPathId, ClassIDType.GameObject, useLightweight: false);
                if (rootGo?.m_Components == null)
                {
                    return null;
                }

                long startTrPathId = 0;
                for (int c = 0; c < rootGo.m_Components.Length; c++)
                {
                    var compPtr = rootGo.m_Components[c];
                    if (compPtr != null
                        && !compPtr.IsNull
                        && compPtr.m_FileID == 0
                        && file.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                        && compInfo != null
                        && ClassIDTypeHelper.FromClassId(compInfo.classID) is ClassIDType.Transform or ClassIDType.RectTransform)
                    {
                        startTrPathId = compPtr.m_PathID;
                        break;
                    }
                }

                string? CheckGameObjectForMesh(GameObject? go, out string? fallbackMeshFilterMeshId)
                {
                    fallbackMeshFilterMeshId = null;
                    if (go?.m_Components == null)
                    {
                        return null;
                    }

                    for (int c = 0; c < go.m_Components.Length; c++)
                    {
                        var compPtr = go.m_Components[c];
                        if (compPtr == null || compPtr.IsNull || compPtr.m_FileID != 0)
                        {
                            continue;
                        }

                        if (!file.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo) || compInfo == null)
                        {
                            continue;
                        }

                        var compType = ClassIDTypeHelper.FromClassId(compInfo.classID);
                        if (compType == ClassIDType.SkinnedMeshRenderer)
                        {
                            if (ReadEphemeralObject(file, reader, compInfo, useLightweight: true) is SkinnedMeshRenderer smr
                                && smr.m_Mesh != null
                                && !smr.m_Mesh.IsNull)
                            {
                                var smrMeshId = smr.m_Mesh.m_FileID == 0
                                    ? AssetHandle.BuildUniqueID(file, smr.m_Mesh.m_PathID)
                                    : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(file, smr.m_Mesh, ClassIDType.Mesh);
                                if (!string.IsNullOrWhiteSpace(smrMeshId))
                                {
                                    return smrMeshId;
                                }
                            }
                        }
                        else if (compType == ClassIDType.MeshFilter && fallbackMeshFilterMeshId == null)
                        {
                            if (ReadEphemeralObject(file, reader, compInfo, useLightweight: false) is MeshFilter mf
                                && mf.m_Mesh != null
                                && !mf.m_Mesh.IsNull)
                            {
                                var mfMeshId = mf.m_Mesh.m_FileID == 0
                                    ? AssetHandle.BuildUniqueID(file, mf.m_Mesh.m_PathID)
                                    : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(file, mf.m_Mesh, ClassIDType.Mesh);
                                if (!string.IsNullOrWhiteSpace(mfMeshId))
                                {
                                    fallbackMeshFilterMeshId = mfMeshId;
                                }
                            }
                        }
                    }

                    return null;
                }

                string? bestFallback = null;
                var directSmr = CheckGameObjectForMesh(rootGo, out var rootFallback);
                if (!string.IsNullOrWhiteSpace(directSmr))
                {
                    return directSmr;
                }
                bestFallback ??= rootFallback;

                if (startTrPathId == 0)
                {
                    return bestFallback;
                }

                var visited = new HashSet<long> { startTrPathId };
                var queue = new Queue<long>();
                queue.Enqueue(startTrPathId);

                while (queue.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var trPathId = queue.Dequeue();
                    var tr = ReadEphemeralLocalObject<Transform>(file, reader, trPathId, expectedType: null, useLightweight: false);
                    if (tr == null)
                    {
                        continue;
                    }

                    if (trPathId != startTrPathId && tr.m_GameObject != null && !tr.m_GameObject.IsNull && tr.m_GameObject.m_FileID == 0)
                    {
                        var childGo = ReadEphemeralLocalObject<GameObject>(file, reader, tr.m_GameObject.m_PathID, ClassIDType.GameObject, useLightweight: false);
                        var smrMesh = CheckGameObjectForMesh(childGo, out var childFallback);
                        if (!string.IsNullOrWhiteSpace(smrMesh))
                        {
                            return smrMesh;
                        }
                        bestFallback ??= childFallback;
                    }

                    if (tr.m_Children != null)
                    {
                        for (int c = 0; c < tr.m_Children.Length; c++)
                        {
                            var childPtr = tr.m_Children[c];
                            if (childPtr != null && !childPtr.IsNull && childPtr.m_FileID == 0 && visited.Add(childPtr.m_PathID))
                            {
                                queue.Enqueue(childPtr.m_PathID);
                            }
                        }
                    }
                }

                return bestFallback;
            }

            void ScoreAvatarCandidate(Avatar avatar, SerializedFile ownerFile, bool sameFile)
            {
                if (clipBindings.Count == 0 || avatar == null || ownerFile == null)
                {
                    return;
                }

                var avatarId = AssetHandle.BuildUniqueID(ownerFile, avatar.m_PathID);
                if (string.IsNullOrWhiteSpace(avatarId) || !seenAvatarIds.Add(avatarId))
                {
                    return;
                }

                var rigHashes = clip.m_Legacy
                    ? AssetStudio.Modding.SemanticGraphService.ExtractAvatarRigBoneHashes(avatar)
                    : AssetStudio.Modding.SemanticGraphService.ExtractAvatarBindingPathHashes(avatar);
                if (rigHashes.Count == 0)
                {
                    return;
                }

                var overlap = clipBindings.Count(rigHashes.Contains);
                if (IsStrongAnimationAvatarMatch(clipBindings.Count, overlap))
                {
                    scoredAvatars.Add((ownerFile, avatar.m_PathID, avatarId, overlap, sameFile));
                }
            }

            using var localReader = sourceFile.reader.Clone();

            // Pass A (zero-limit, zero-retention streaming): scan 100% of AnimatorController,
            // AnimatorOverrideController, Animation, and Avatar in clip.assetsFile sorted by byteStart.
            var passAInfos = CollectOffsetSortedObjectInfos(
                sourceFile,
                static type => type is ClassIDType.AnimatorController
                    or ClassIDType.AnimatorOverrideController
                    or ClassIDType.Animation
                    or ClassIDType.Avatar);

            for (int i = 0; i < passAInfos.Count; i++)
            {
                if ((i & 0x3F) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var info = passAInfos[i];
                var obj = ReadEphemeralObject(sourceFile, localReader, info, useLightweight: true);
                if (obj is AnimatorController ctrl)
                {
                    var clips = ctrl.m_AnimationClips;
                    if (clips != null)
                    {
                        for (int c = 0; c < clips.Length; c++)
                        {
                            var clipPtr = clips[c];
                            if (clipPtr != null && !clipPtr.IsNull && TryPPtrMatchTarget(sourceFile, clipPtr.m_FileID, clipPtr.m_PathID, clip, clipId))
                            {
                                matchedControllerPathIds.Add(info.m_PathID);
                                matchedControllerAssetIds.Add(AssetHandle.BuildUniqueID(sourceFile, info.m_PathID));
                                break;
                            }
                        }
                    }
                }
                else if (obj is AnimatorOverrideController aoc)
                {
                    var overrides = aoc.m_Clips;
                    if (overrides != null)
                    {
                        for (int c = 0; c < overrides.Length; c++)
                        {
                            var ov = overrides[c];
                            if (ov == null)
                            {
                                continue;
                            }

                            bool matchesOriginal = ov.m_OriginalClip != null
                                && !ov.m_OriginalClip.IsNull
                                && TryPPtrMatchTarget(sourceFile, ov.m_OriginalClip.m_FileID, ov.m_OriginalClip.m_PathID, clip, clipId);
                            bool matchesOverride = ov.m_OverrideClip != null
                                && !ov.m_OverrideClip.IsNull
                                && TryPPtrMatchTarget(sourceFile, ov.m_OverrideClip.m_FileID, ov.m_OverrideClip.m_PathID, clip, clipId);
                            if (matchesOriginal || matchesOverride)
                            {
                                matchedControllerPathIds.Add(info.m_PathID);
                                matchedControllerAssetIds.Add(AssetHandle.BuildUniqueID(sourceFile, info.m_PathID));
                                break;
                            }
                        }
                    }
                }
                else if (obj is Animation legacyAnim)
                {
                    var anims = legacyAnim.m_Animations;
                    bool matchesClip = false;
                    if (anims != null)
                    {
                        for (int a = 0; a < anims.Length; a++)
                        {
                            var animPtr = anims[a];
                            if (animPtr != null && !animPtr.IsNull && TryPPtrMatchTarget(sourceFile, animPtr.m_FileID, animPtr.m_PathID, clip, clipId))
                            {
                                matchesClip = true;
                                break;
                            }
                        }
                    }

                    if (matchesClip && legacyAnim.m_GameObject != null && !legacyAnim.m_GameObject.IsNull && legacyAnim.m_GameObject.m_FileID == 0)
                    {
                        var foundMeshId = FindFirstSubtreeMeshAssetIdEphemeral(sourceFile, localReader, legacyAnim.m_GameObject.m_PathID, cancellationToken);
                        if (!string.IsNullOrWhiteSpace(foundMeshId))
                        {
                            addCandidate(null, null, string.Empty, foundMeshId, "Local rig");
                            backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                                clipId,
                                AssetHandle.BuildUniqueID(sourceFile, info.m_PathID),
                                string.Empty,
                                foundMeshId,
                                string.Empty,
                                "LegacyAnimation",
                                9000));
                            discoveredAny = true;
                        }
                    }
                }
                else if (obj is Avatar avatar)
                {
                    ScoreAvatarCandidate(avatar, sourceFile, sameFile: true);
                }
            }

            // Also inspect already-materialized controllers & avatars in other loaded files (using SnapshotObjects()).
            var otherLoadedFiles = new List<SerializedFile>();
            foreach (var loadedFile in GetLoadedFilesSnapshot())
            {
                if (loadedFile != null && !ReferenceEquals(loadedFile, sourceFile))
                {
                    otherLoadedFiles.Add(loadedFile);
                }
            }

            foreach (var otherFile in otherLoadedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snapshot = otherFile.SnapshotObjects();
                for (int i = 0; i < snapshot.Length; i++)
                {
                    var obj = snapshot[i];
                    if (obj is Avatar otherAvatar)
                    {
                        ScoreAvatarCandidate(otherAvatar, otherFile, sameFile: false);
                    }
                    else if (obj is AnimatorController otherCtrl && otherCtrl.m_AnimationClips != null)
                    {
                        for (int c = 0; c < otherCtrl.m_AnimationClips.Length; c++)
                        {
                            var clipPtr = otherCtrl.m_AnimationClips[c];
                            if (clipPtr != null && !clipPtr.IsNull && TryPPtrMatchTarget(otherFile, clipPtr.m_FileID, clipPtr.m_PathID, clip, clipId))
                            {
                                matchedControllerAssetIds.Add(AssetHandle.BuildUniqueID(otherFile, otherCtrl.m_PathID));
                                break;
                            }
                        }
                    }
                    else if (obj is AnimatorOverrideController otherAoc && otherAoc.m_Clips != null)
                    {
                        for (int c = 0; c < otherAoc.m_Clips.Length; c++)
                        {
                            var ov = otherAoc.m_Clips[c];
                            if (ov == null) continue;
                            bool hit = (ov.m_OriginalClip != null && !ov.m_OriginalClip.IsNull && TryPPtrMatchTarget(otherFile, ov.m_OriginalClip.m_FileID, ov.m_OriginalClip.m_PathID, clip, clipId))
                                || (ov.m_OverrideClip != null && !ov.m_OverrideClip.IsNull && TryPPtrMatchTarget(otherFile, ov.m_OverrideClip.m_FileID, ov.m_OverrideClip.m_PathID, clip, clipId));
                            if (hit)
                            {
                                matchedControllerAssetIds.Add(AssetHandle.BuildUniqueID(otherFile, otherAoc.m_PathID));
                                break;
                            }
                        }
                    }
                }
            }

            // Pass B (only if controllers matched): stream 100% of Animator objects ephemerally,
            // resolving ONLY matched animators' m_GameObject -> SkinnedMeshRenderer / Avatar on demand.
            if (matchedControllerPathIds.Count > 0 || matchedControllerAssetIds.Count > 0)
            {
                bool DoesAnimatorMatchController(SerializedFile animFile, Animator animator)
                {
                    if (animator.m_Controller == null || animator.m_Controller.IsNull)
                    {
                        return false;
                    }

                    if (animator.m_Controller.m_FileID == 0
                        && ReferenceEquals(animFile, sourceFile)
                        && matchedControllerPathIds.Contains(animator.m_Controller.m_PathID))
                    {
                        return true;
                    }

                    var ctrlId = animator.m_Controller.m_FileID == 0
                        ? AssetHandle.BuildUniqueID(animFile, animator.m_Controller.m_PathID)
                        : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(animFile, animator.m_Controller, ClassIDType.RuntimeAnimatorController);
                    return !string.IsNullOrWhiteSpace(ctrlId) && matchedControllerAssetIds.Contains(ctrlId);
                }

                var animatorInfos = CollectOffsetSortedObjectInfos(sourceFile, static t => t == ClassIDType.Animator);
                for (int i = 0; i < animatorInfos.Count; i++)
                {
                    if ((i & 0x3F) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var info = animatorInfos[i];
                    if (ReadEphemeralObject(sourceFile, localReader, info, useLightweight: false) is not Animator animator)
                    {
                        continue;
                    }

                    if (!DoesAnimatorMatchController(sourceFile, animator))
                    {
                        continue;
                    }

                    var avatarId = animator.m_Avatar != null && !animator.m_Avatar.IsNull
                        ? (animator.m_Avatar.m_FileID == 0
                            ? AssetHandle.BuildUniqueID(sourceFile, animator.m_Avatar.m_PathID)
                            : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(sourceFile, animator.m_Avatar, ClassIDType.Avatar))
                        : string.Empty;
                    var meshId = animator.m_GameObject != null && !animator.m_GameObject.IsNull && animator.m_GameObject.m_FileID == 0
                        ? FindFirstSubtreeMeshAssetIdEphemeral(sourceFile, localReader, animator.m_GameObject.m_PathID, cancellationToken) ?? string.Empty
                        : string.Empty;

                    if (!string.IsNullOrWhiteSpace(avatarId) || !string.IsNullOrWhiteSpace(meshId))
                    {
                        var animatorId = AssetHandle.BuildUniqueID(sourceFile, info.m_PathID);
                        addCandidate(null, null, avatarId, meshId, "Local controller");
                        backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                            clipId,
                            animatorId,
                            avatarId,
                            meshId,
                            string.Empty,
                            "AnimatorController",
                            9500));
                        discoveredAny = true;
                    }
                }

                foreach (var otherFile in otherLoadedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var snapshot = otherFile.SnapshotObjects();
                    FileReader? otherReader = null;
                    try
                    {
                        for (int i = 0; i < snapshot.Length; i++)
                        {
                            if (snapshot[i] is not Animator otherAnimator || !DoesAnimatorMatchController(otherFile, otherAnimator))
                            {
                                continue;
                            }

                            var avatarId = otherAnimator.m_Avatar != null && !otherAnimator.m_Avatar.IsNull
                                ? (otherAnimator.m_Avatar.m_FileID == 0
                                    ? AssetHandle.BuildUniqueID(otherFile, otherAnimator.m_Avatar.m_PathID)
                                    : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(otherFile, otherAnimator.m_Avatar, ClassIDType.Avatar))
                                : string.Empty;
                            string meshId = string.Empty;
                            if (otherFile.reader != null
                                && otherAnimator.m_GameObject != null
                                && !otherAnimator.m_GameObject.IsNull
                                && otherAnimator.m_GameObject.m_FileID == 0)
                            {
                                otherReader ??= otherFile.reader.Clone();
                                meshId = FindFirstSubtreeMeshAssetIdEphemeral(otherFile, otherReader, otherAnimator.m_GameObject.m_PathID, cancellationToken) ?? string.Empty;
                            }

                            if (!string.IsNullOrWhiteSpace(avatarId) || !string.IsNullOrWhiteSpace(meshId))
                            {
                                var animatorId = AssetHandle.BuildUniqueID(otherFile, otherAnimator.m_PathID);
                                addCandidate(null, null, avatarId, meshId, "Local controller");
                                backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                                    clipId,
                                    animatorId,
                                    avatarId,
                                    meshId,
                                    string.Empty,
                                    "AnimatorController",
                                    9500));
                                discoveredAny = true;
                            }
                        }
                    }
                    finally
                    {
                        otherReader?.Dispose();
                    }
                }
            }

            // Emit top Avatar bone-hash matches discovered during Pass A (materializing ONLY the top <= 4 winners).
            if (scoredAvatars.Count > 0)
            {
                var bestOverlap = scoredAvatars.Max(m => m.Overlap);
                var topAvatarMatches = scoredAvatars
                    .Where(m => m.Overlap >= Math.Max(6, bestOverlap / 2))
                    .OrderByDescending(m => m.Overlap)
                    .ThenByDescending(m => m.SameFile)
                    .Take(4)
                    .ToList();

                // Stream Animator objects in sourceFile once to pair any top-4 local avatars with their subtree Mesh.
                var meshByAvatarId = new Dictionary<string, string>(StringComparer.Ordinal);
                var targetAvatarIds = new HashSet<string>(topAvatarMatches.Select(m => m.AvatarId), StringComparer.Ordinal);
                var localAnimatorInfos = CollectOffsetSortedObjectInfos(sourceFile, static t => t == ClassIDType.Animator);
                for (int i = 0; i < localAnimatorInfos.Count && meshByAvatarId.Count < targetAvatarIds.Count; i++)
                {
                    if ((i & 0x3F) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    if (ReadEphemeralObject(sourceFile, localReader, localAnimatorInfos[i], useLightweight: false) is not Animator anim
                        || anim.m_Avatar == null
                        || anim.m_Avatar.IsNull)
                    {
                        continue;
                    }

                    var animAvatarId = anim.m_Avatar.m_FileID == 0
                        ? AssetHandle.BuildUniqueID(sourceFile, anim.m_Avatar.m_PathID)
                        : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(sourceFile, anim.m_Avatar, ClassIDType.Avatar);
                    if (string.IsNullOrWhiteSpace(animAvatarId)
                        || !targetAvatarIds.Contains(animAvatarId)
                        || meshByAvatarId.ContainsKey(animAvatarId))
                    {
                        continue;
                    }

                    if (anim.m_GameObject != null && !anim.m_GameObject.IsNull && anim.m_GameObject.m_FileID == 0)
                    {
                        var subtreeMesh = FindFirstSubtreeMeshAssetIdEphemeral(sourceFile, localReader, anim.m_GameObject.m_PathID, cancellationToken);
                        if (!string.IsNullOrWhiteSpace(subtreeMesh))
                        {
                            meshByAvatarId[animAvatarId] = subtreeMesh;
                        }
                    }
                }

                foreach (var match in topAvatarMatches)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Avatar? resolvedAvatar = null;
                    if (match.File.TryGetObject(match.PathId, out var existingObj) && existingObj is Avatar existingAvatar)
                    {
                        resolvedAvatar = existingAvatar;
                    }
                    else
                    {
                        var avHandle = assetsManager.ProjectIndex?.GetHandle(match.File, match.PathId)
                            ?? assetsManager.ProjectIndex?.GetHandle(match.AvatarId);
                        if (avHandle != null)
                        {
                            if (avHandle.SourceFile?.reader == null)
                            {
                                avHandle.SourceFile = match.File;
                            }

                            var readerToUse = ReferenceEquals(avHandle.SourceFile, sourceFile) ? localReader : null;
                            resolvedAvatar = assetsManager.ResolveHandle(avHandle, readerToUse) as Avatar;
                        }
                    }

                    meshByAvatarId.TryGetValue(match.AvatarId, out var avatarMeshId);
                    avatarMeshId ??= string.Empty;

                    addCandidate(resolvedAvatar, null, match.AvatarId, avatarMeshId, "Local bone match");
                    backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                        clipId,
                        string.Empty,
                        match.AvatarId,
                        avatarMeshId,
                        string.Empty,
                        "BoneHashMatch",
                        match.Overlap * 100,
                        match.Overlap,
                        clipBindings.Count));
                    discoveredAny = true;
                }
            }

            // Pass C (ONLY if no controller/legacy or avatar matched): stream 100% of SkinnedMeshRenderer
            // objects ephemerally and resolve ONLY their bone transforms on demand via ObjectInfoDic + localReader
            // (never materializing hundreds of thousands of unrelated GameObjects/Transforms!).
            if (!discoveredAny && scoredAvatars.Count == 0 && clipBindings.Count > 0)
            {
                var scoredRenderers = new List<(string MeshId, int Overlap, bool SameFile)>();
                var seenMeshKeys = new HashSet<string>(StringComparer.Ordinal);

                void ScanFileSmrTransformRigs(SerializedFile file, FileReader? reader, bool sameFile)
                {
                    if (file?.ObjectInfoDic == null)
                    {
                        return;
                    }

                    // Small per-file ephemeral metadata cache for visited Transform nodes (never retains AssetStudio.Object!).
                    var transformMetaCache = new Dictionary<long, (long FatherPathId, string GoName, bool HasAnimator)>();

                    bool TryGetTransformMeta(long trPathId, FileReader? activeReader, out (long FatherPathId, string GoName, bool HasAnimator) meta)
                    {
                        if (transformMetaCache.TryGetValue(trPathId, out meta))
                        {
                            return true;
                        }

                        Transform? tr = null;
                        if (file.TryGetObject(trPathId, out var existingTr))
                        {
                            tr = existingTr as Transform;
                        }
                        else if (activeReader != null)
                        {
                            tr = ReadEphemeralLocalObject<Transform>(file, activeReader, trPathId, expectedType: null, useLightweight: false);
                        }

                        if (tr == null)
                        {
                            meta = default;
                            return false;
                        }

                        long fatherId = (tr.m_Father != null && !tr.m_Father.IsNull && tr.m_Father.m_FileID == 0)
                            ? tr.m_Father.m_PathID
                            : 0;
                        string goName = string.Empty;
                        bool hasAnimator = false;

                        if (tr.m_GameObject != null && !tr.m_GameObject.IsNull && tr.m_GameObject.m_FileID == 0)
                        {
                            GameObject? go = null;
                            if (file.TryGetObject(tr.m_GameObject.m_PathID, out var existingGo))
                            {
                                go = existingGo as GameObject;
                            }
                            else if (activeReader != null)
                            {
                                go = ReadEphemeralLocalObject<GameObject>(file, activeReader, tr.m_GameObject.m_PathID, ClassIDType.GameObject, useLightweight: false);
                            }

                            if (go != null)
                            {
                                goName = go.m_Name ?? string.Empty;
                                if (go.m_Components != null)
                                {
                                    for (int c = 0; c < go.m_Components.Length; c++)
                                    {
                                        var compPtr = go.m_Components[c];
                                        if (compPtr != null
                                            && !compPtr.IsNull
                                            && compPtr.m_FileID == 0
                                            && file.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                                            && compInfo != null
                                            && ClassIDTypeHelper.FromClassId(compInfo.classID) == ClassIDType.Animator)
                                        {
                                            hasAnimator = true;
                                            break;
                                        }
                                    }
                                }
                            }
                        }

                        meta = (fatherId, goName, hasAnimator);
                        // Bound ephemeral metadata table cleanly if scanning an enormous file.
                        if (transformMetaCache.Count >= 65_536)
                        {
                            transformMetaCache.Clear();
                        }

                        transformMetaCache[trPathId] = meta;
                        return true;
                    }

                    void EvaluateSmr(SkinnedMeshRenderer smr, FileReader? activeReader)
                    {
                        if (smr.m_Bones == null || smr.m_Bones.Length == 0 || smr.m_Mesh == null || smr.m_Mesh.IsNull)
                        {
                            return;
                        }

                        var smrMeshId = smr.m_Mesh.m_FileID == 0
                            ? AssetHandle.BuildUniqueID(file, smr.m_Mesh.m_PathID)
                            : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(file, smr.m_Mesh, ClassIDType.Mesh);
                        if (string.IsNullOrWhiteSpace(smrMeshId) || !seenMeshKeys.Add(smrMeshId))
                        {
                            return;
                        }

                        var rigHashes = new HashSet<uint>();
                        var pathSegments = new List<string>(24);
                        var pathHasAnimator = new List<bool>(24);
                        var visitedBones = new HashSet<long>();

                        for (int b = 0; b < smr.m_Bones.Length; b++)
                        {
                            var bonePtr = smr.m_Bones[b];
                            if (bonePtr == null || bonePtr.IsNull || bonePtr.m_FileID != 0)
                            {
                                continue;
                            }

                            pathSegments.Clear();
                            pathHasAnimator.Clear();
                            visitedBones.Clear();
                            long curId = bonePtr.m_PathID;

                            for (int depth = 0; curId != 0 && depth < 64 && visitedBones.Add(curId); depth++)
                            {
                                if (!TryGetTransformMeta(curId, activeReader, out var meta))
                                {
                                    break;
                                }

                                pathSegments.Add(meta.GoName);
                                pathHasAnimator.Add(meta.HasAnimator);
                                curId = meta.FatherPathId;
                            }

                            if (pathSegments.Count == 0)
                            {
                                continue;
                            }

                            bool emittedAnimatorRelative = false;
                            for (int a = 1; a < pathHasAnimator.Count; a++)
                            {
                                if (!pathHasAnimator[a])
                                {
                                    continue;
                                }

                                emittedAnimatorRelative = true;
                                var sb = new System.Text.StringBuilder(128);
                                for (int s = a - 1; s >= 0; s--)
                                {
                                    var seg = pathSegments[s];
                                    if (string.IsNullOrEmpty(seg))
                                    {
                                        break;
                                    }

                                    if (sb.Length > 0) sb.Append('/');
                                    sb.Append(seg);
                                    var h = AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(sb.ToString());
                                    if (h != 0) rigHashes.Add(h);
                                }
                            }

                            if (!emittedAnimatorRelative)
                            {
                                pathSegments.Reverse();
                                var nonEmpty = pathSegments.Where(s => !string.IsNullOrEmpty(s)).ToList();
                                if (nonEmpty.Count > 0)
                                {
                                    for (int strip = 0; strip < Math.Min(3, nonEmpty.Count); strip++)
                                    {
                                        var candidatePath = string.Join("/", nonEmpty.Skip(strip));
                                        var fh = AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(candidatePath);
                                        if (fh != 0) rigHashes.Add(fh);
                                    }

                                    var leafHash = AssetStudio.Modding.SemanticGraphService.ComputeUnityBonePathHash(nonEmpty[^1]);
                                    if (leafHash != 0) rigHashes.Add(leafHash);
                                }
                            }
                        }

                        if (rigHashes.Count == 0)
                        {
                            return;
                        }

                        var overlap = clipBindings.Count(rigHashes.Contains);
                        if (IsStrongAnimationAvatarMatch(clipBindings.Count, overlap))
                        {
                            scoredRenderers.Add((smrMeshId, overlap, sameFile));
                        }
                    }

                    if (sameFile && reader != null)
                    {
                        var smrInfos = CollectOffsetSortedObjectInfos(file, static t => t == ClassIDType.SkinnedMeshRenderer);
                        for (int i = 0; i < smrInfos.Count; i++)
                        {
                            if ((i & 0x3F) == 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                            }

                            if (ReadEphemeralObject(file, reader, smrInfos[i], useLightweight: true) is SkinnedMeshRenderer smr)
                            {
                                EvaluateSmr(smr, reader);
                            }
                        }
                    }
                    else
                    {
                        var snapshot = file.SnapshotObjects();
                        for (int i = 0; i < snapshot.Length; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (snapshot[i] is SkinnedMeshRenderer smr)
                            {
                                EvaluateSmr(smr, activeReader: null);
                            }
                        }
                    }
                }

                ScanFileSmrTransformRigs(sourceFile, localReader, sameFile: true);
                foreach (var otherFile in otherLoadedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ScanFileSmrTransformRigs(otherFile, reader: null, sameFile: false);
                }

                var bestRendererOverlap = scoredRenderers.Count > 0 ? scoredRenderers.Max(m => m.Overlap) : 0;
                foreach (var match in scoredRenderers
                    .Where(m => m.Overlap >= Math.Max(3, bestRendererOverlap / 2))
                    .OrderByDescending(m => m.Overlap)
                    .ThenByDescending(m => m.SameFile)
                    .Take(4))
                {
                    addCandidate(null, null, string.Empty, match.MeshId, "Local transform rig");
                    backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                        clipId,
                        string.Empty,
                        string.Empty,
                        match.MeshId,
                        string.Empty,
                        "BoneHashMatch",
                        match.Overlap * 100,
                        match.Overlap,
                        clipBindings.Count));
                }
            }

            if (backfill.HasRelations)
            {
                EnqueueLazySemanticRelationsBackfill(backfill);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Local animation fallback failed for {clip.m_Name}: {ex.Message}");
        }
    }

    private PreviewCandidateItem? SelectAnimationClipPreviewCandidate(
        AnimationClip clip,
        IReadOnlyList<PreviewCandidateItem> candidates,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId = null,
        string? preferredMeshId = null)
    {
        return SelectBestAnimationClipCandidate(
            clip,
            candidates,
            preferredAvatar,
            preferredMesh,
            preferredAvatarId,
            preferredMeshId,
            IsAnimationClipCompatibleWithAvatar,
            IsAnimationClipCompatibleWithMesh);
    }

    internal static PreviewCandidateItem? SelectBestAnimationClipCandidate(
        AnimationClip clip,
        IReadOnlyList<PreviewCandidateItem> candidates,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        Func<AnimationClip, Avatar, bool>? isCompatibleWithAvatar = null,
        Func<AnimationClip, Mesh, bool>? isCompatibleWithMesh = null)
    {
        if (candidates == null || candidates.Count == 0)
        {
            return null;
        }

        // 1. Explicit user/preferred match
        if (preferredAvatar != null
            || preferredMesh != null
            || !string.IsNullOrWhiteSpace(preferredAvatarId)
            || !string.IsNullOrWhiteSpace(preferredMeshId))
        {
            var preferred = candidates.FirstOrDefault(candidate =>
                (preferredAvatar == null || AreSamePreviewObject(candidate.Avatar, preferredAvatar))
                && (preferredMesh == null || AreSamePreviewObject(candidate.Mesh, preferredMesh))
                && (string.IsNullOrWhiteSpace(preferredAvatarId) || string.Equals(candidate.AvatarId, preferredAvatarId, StringComparison.Ordinal))
                && (string.IsNullOrWhiteSpace(preferredMeshId) || string.Equals(candidate.MeshId, preferredMeshId, StringComparison.Ordinal)));
            if (preferred != null)
            {
                return preferred;
            }
        }

        static bool HasAvatar(PreviewCandidateItem c) =>
            c.Avatar != null || !string.IsNullOrWhiteSpace(c.AvatarId);
        static bool HasMesh(PreviewCandidateItem c) =>
            c.Mesh != null || !string.IsNullOrWhiteSpace(c.MeshId);
        static bool IsBroadMultiVariantGroup(PreviewCandidateItem c) =>
            c.IsModelGroup
            && ((!string.IsNullOrWhiteSpace(c.ModelGroupKind)
                    && (c.ModelGroupKind.Contains("Broad", StringComparison.OrdinalIgnoreCase)
                        || c.ModelGroupKind.Contains("Container", StringComparison.OrdinalIgnoreCase)
                        || c.ModelGroupKind.Contains("Scene", StringComparison.OrdinalIgnoreCase)))
                || (c.ModelGroupConfidence > 0 && c.ModelGroupConfidence < 70 && c.ModelGroupMeshCount > 24));

        // 2. Clip-linked single-root ModelGroup with Avatar + Mesh (preferring single-root active targets over broad multi-variant piles)
        var linkedSingleRootGroupWithAvatar = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && c.IsModelGroup && !IsBroadMultiVariantGroup(c) && HasAvatar(c) && HasMesh(c));
        if (linkedSingleRootGroupWithAvatar != null)
        {
            return linkedSingleRootGroupWithAvatar;
        }

        var linkedModelGroupWithAvatar = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && c.IsModelGroup && HasAvatar(c) && HasMesh(c));
        if (linkedModelGroupWithAvatar != null)
        {
            return linkedModelGroupWithAvatar;
        }

        // 3. Clip-linked Avatar + Mesh (lazy IDs or loaded objects)
        var linkedAvatarAndMesh = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && HasAvatar(c) && HasMesh(c));
        if (linkedAvatarAndMesh != null)
        {
            return linkedAvatarAndMesh;
        }

        // 4. Clip-linked ModelGroup with Mesh (preferring single-root active targets over broad multi-variant piles)
        var linkedSingleRootGroup = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && c.IsModelGroup && !IsBroadMultiVariantGroup(c) && HasMesh(c));
        if (linkedSingleRootGroup != null)
        {
            return linkedSingleRootGroup;
        }

        var linkedModelGroup = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && c.IsModelGroup && HasMesh(c));
        if (linkedModelGroup != null)
        {
            return linkedModelGroup;
        }

        // 5. Clip-linked Mesh-only
        var linkedMeshOnly = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && HasMesh(c));
        if (linkedMeshOnly != null)
        {
            return linkedMeshOnly;
        }

        // 6. Current preview Avatar + Mesh ONLY if bone-compatible with clip
        bool IsCurrentCandidateCompatible(PreviewCandidateItem c)
        {
            if (c.Avatar != null)
            {
                return c.Avatar.m_Avatar?.m_AvatarSkeleton?.m_Node != null
                    && isCompatibleWithAvatar != null
                    && isCompatibleWithAvatar(clip, c.Avatar);
            }

            if (c.Mesh != null)
            {
                return isCompatibleWithMesh != null && isCompatibleWithMesh(clip, c.Mesh);
            }

            return false;
        }

        var compatibleCurrentWithMesh = candidates.FirstOrDefault(c =>
            c.IsCurrentPreviewFallback
            && c.Mesh != null
            && IsCurrentCandidateCompatible(c));
        if (compatibleCurrentWithMesh != null)
        {
            return compatibleCurrentWithMesh;
        }

        // 7. Clip-linked Avatar-only (lazy ID or loaded object)
        var linkedAvatarOnly = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && HasAvatar(c));
        if (linkedAvatarOnly != null)
        {
            return linkedAvatarOnly;
        }

        // 8. Remaining non-Current fallback, or compatible Current fallback only (never pick an incompatible Current fallback)
        return candidates.FirstOrDefault(c => !c.IsCurrentPreviewFallback)
            ?? candidates.FirstOrDefault(c => c.IsCurrentPreviewFallback && IsCurrentCandidateCompatible(c));
    }

    private PreviewCandidateItem? ResolveAnimationClipPreviewCandidate(PreviewCandidateItem? candidate, bool cacheRelation = true)
    {
        if (candidate == null)
        {
            return null;
        }

        var avatar = candidate.Avatar;
        var mesh = candidate.Mesh;
        if (avatar == null && !string.IsNullOrWhiteSpace(candidate.AvatarId))
        {
            avatar = ResolveAvatarPreviewCandidate(candidate.AvatarId);
        }

        if (mesh == null && !string.IsNullOrWhiteSpace(candidate.MeshId))
        {
            mesh = ResolveMeshPreviewCandidate(candidate.MeshId);
        }

        if (mesh == null && avatar != null)
        {
            mesh = ResolveFirstMeshForAvatar(avatar);
        }

        if (cacheRelation && avatar != null && mesh != null)
        {
            CacheAvatarMeshRelation(avatar, mesh);
        }

        return new PreviewCandidateItem
        {
            AnimationClip = candidate.AnimationClip,
            Avatar = avatar,
            Mesh = mesh,
            AvatarId = !string.IsNullOrWhiteSpace(candidate.AvatarId) ? candidate.AvatarId : GetPreviewObjectKey(avatar),
            MeshId = !string.IsNullOrWhiteSpace(candidate.MeshId) ? candidate.MeshId : GetPreviewObjectKey(mesh),
            ModelGroupId = candidate.ModelGroupId,
            ModelGroupName = candidate.ModelGroupName,
            ModelGroupKind = candidate.ModelGroupKind,
            ModelGroupMeshIds = candidate.ModelGroupMeshIds,
            ModelGroupMeshInfos = candidate.ModelGroupMeshInfos,
            ModelGroupMeshes = candidate.ModelGroupMeshes,
            ModelGroupTransforms = candidate.ModelGroupTransforms,
            ModelGroupMeshCount = candidate.ModelGroupMeshCount,
            ModelGroupConfidence = candidate.ModelGroupConfidence,
            IsCurrentPreviewFallback = candidate.IsCurrentPreviewFallback,
            Label = candidate.Label
        };
    }

    private void QueueAnimationClipPreviewCandidateBuild(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        PreviewCandidateItem? selectedCandidate)
    {
        QueueAnimationClipPreviewAsync(
            clip,
            preferredAvatar,
            preferredMesh,
            preferredAvatarId,
            preferredMeshId,
            rebuildCandidateControls: true,
            selectedCandidate: selectedCandidate);
    }

    private List<Avatar> FindCandidateAvatarsForAnimationClip(AnimationClip clip)
    {
        var avatars = new List<Avatar>();
        var seenAvatarIds = new HashSet<string>(StringComparer.Ordinal);

        void AddCandidate(Avatar? avatar)
        {
            if (avatar == null)
            {
                return;
            }

            var avatarId = avatar.assetsFile != null
                ? AssetHandle.BuildUniqueID(avatar.assetsFile, avatar.m_PathID)
                : $"runtime:{avatar.m_PathID}";
            if (seenAvatarIds.Add(avatarId))
            {
                avatars.Add(avatar);
            }
        }

        foreach (var avatar in TryLoadAvatarsForAnimationClipFromSemanticCache(clip))
        {
            AddCandidate(avatar);
        }

        Avatar? cachedAvatar = null;
        lock (previewCacheLock)
        {
            if (animationClipAvatarCache != null)
            {
                animationClipAvatarCache.TryGetValue(clip, out cachedAvatar);
            }
        }
        AddCandidate(cachedAvatar);

        return avatars;
    }

    private List<Avatar> TryLoadAvatarsForAnimationClipFromSemanticCache(AnimationClip clip)
    {
        var avatars = new List<Avatar>();
        if (!assetsManager.LazyLoading || clip.assetsFile == null || currentScanResult == null)
        {
            return avatars;
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (!CanUseLazySemanticRelationCache(folderPath))
        {
            return avatars;
        }

        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        var avatarIds = _sqliteCache.LoadAnimationClipAvatarAssetIds(folderPath, signature, clipAssetId);
        var seenAvatarIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var avatarId in avatarIds)
        {
            if (string.IsNullOrWhiteSpace(avatarId) || !seenAvatarIds.Add(avatarId))
            {
                continue;
            }

            var handle = assetsManager.ProjectIndex.GetHandle(avatarId);
            if (handle == null)
            {
                continue;
            }

            if (ResolveSemanticRelationHandleForPreview(handle) is Avatar avatar)
            {
                avatars.Add(avatar);
            }
        }

        if (avatars.Count > 0)
        {
            lock (previewCacheLock)
            {
                animationClipAvatarCache ??= new WeakPreviewObjectCache<AnimationClip, Avatar>();
                animationClipAvatarCache[clip] = avatars[0];
            }
        }

        return avatars;
    }

    private List<Mesh> TryLoadMeshesForAnimationClipFromSemanticCache(AnimationClip clip)
    {
        var meshes = new List<Mesh>();
        if (!assetsManager.LazyLoading || clip.assetsFile == null || currentScanResult == null)
        {
            return meshes;
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (!CanUseLazySemanticRelationCache(folderPath))
        {
            return meshes;
        }

        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        var meshIds = _sqliteCache.LoadAnimationClipMeshAssetIds(folderPath, signature, clipAssetId);
        var seenMeshIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var meshId in meshIds)
        {
            if (string.IsNullOrWhiteSpace(meshId) || !seenMeshIds.Add(meshId))
            {
                continue;
            }

            var handle = assetsManager.ProjectIndex.GetHandle(meshId);
            if (handle == null)
            {
                continue;
            }

            if (ResolveSemanticRelationHandleForPreview(handle) is Mesh mesh)
            {
                meshes.Add(mesh);
            }
        }

        return meshes;
    }

    internal static bool IsHumanoidMuscleClip(AnimationClip? clip)
    {
        var indexArray = clip?.m_MuscleClip?.m_IndexArray;
        if (indexArray == null || indexArray.Length <= HumanoidMuscleDecoder.RootSlotOffset)
        {
            return false;
        }

        for (var i = HumanoidMuscleDecoder.RootSlotOffset; i < indexArray.Length; i++)
        {
            if (indexArray[i] >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private HashSet<uint> GetCachedOrExtractTransformBindingPaths(AnimationClip clip)
    {
        HashSet<uint>? bindingPaths;
        lock (previewCacheLock)
        {
            animationClipTransformBindingsCache ??= new WeakPreviewValueCache<AnimationClip, HashSet<uint>>();
            animationClipTransformBindingsCache.TryGetValue(clip, out bindingPaths);
        }

        if (bindingPaths == null)
        {
            bindingPaths = GetTransformBindingPathsBackground(clip);
            lock (previewCacheLock)
            {
                animationClipTransformBindingsCache ??= new WeakPreviewValueCache<AnimationClip, HashSet<uint>>();
                animationClipTransformBindingsCache[clip] = bindingPaths;
            }
        }

        return bindingPaths;
    }

    internal bool IsAnimationClipCompatibleWithMesh(AnimationClip clip, Mesh? mesh)
    {
        if (clip == null || mesh == null || mesh.m_BindPose == null || mesh.m_BindPose.Length == 0)
        {
            return false;
        }

        var bindingPaths = GetCachedOrExtractTransformBindingPaths(clip);
        if (bindingPaths.Count == 0)
        {
            return false;
        }

        if (mesh.m_BoneNameHashes != null && mesh.m_BoneNameHashes.Length > 0)
        {
            var meshBoneHashes = new HashSet<uint>(mesh.m_BoneNameHashes.Where(h => h != 0));
            if (meshBoneHashes.Count > 0)
            {
                var overlap = bindingPaths.Count(meshBoneHashes.Contains);
                if (IsStrongAnimationAvatarMatch(bindingPaths.Count, overlap))
                {
                    return true;
                }
            }
        }

        // Fallback for Generic rigs where Mesh.m_BoneNameHashes is empty or all zeros:
        // compute CRC32 hashes of Animator-relative Transform paths from the owning SkinnedMeshRenderer.
        if (mesh.assetsFile != null)
        {
            EnsureLocalHierarchyObjectsLoadedForMesh(mesh);
            var renderer = FindSkinnedRendererForAvatarMesh(null, mesh);
            if (renderer != null && renderer.assetsFile != null)
            {
                var animatorRoots = CollectAncestorAndFileAnimatorRoots(renderer.assetsFile, renderer);
                var transformHashes = Services.MeshPreviewSkeletonBuilder.ComputeRendererTransformBoneHashes(
                    renderer.assetsFile,
                    renderer,
                    animatorRoots);
                if (transformHashes.Count > 0)
                {
                    var overlap = bindingPaths.Count(transformHashes.Contains);
                    return IsStrongAnimationAvatarMatch(bindingPaths.Count, overlap);
                }
            }
        }

        return false;
    }

    private bool IsAnimationClipCompatibleWithAvatar(AnimationClip clip, Avatar avatar)
    {
        lock (previewCacheLock)
        {
            if (animationClipAvatarCache != null
                && animationClipAvatarCache.TryGetValue(clip, out var cachedAvatar)
                && ReferenceEquals(cachedAvatar, avatar))
            {
                return true;
            }
        }

        var bindingPaths = GetCachedOrExtractTransformBindingPaths(clip);
        if (bindingPaths.Count == 0)
        {
            return IsHumanoidMuscleClip(clip) && AssetExportHelper.IsHumanoidAvatar(avatar);
        }

        var avatarPathHashes = clip.m_Legacy
            ? AssetStudio.Modding.SemanticGraphService.ExtractAvatarRigBoneHashes(avatar)
            : AssetStudio.Modding.SemanticGraphService.ExtractAvatarBindingPathHashes(avatar);
        if (avatarPathHashes.Count == 0)
        {
            return false;
        }

        var overlap = bindingPaths.Count(avatarPathHashes.Contains);
        return IsStrongAnimationAvatarMatch(bindingPaths.Count, overlap);
    }
}
