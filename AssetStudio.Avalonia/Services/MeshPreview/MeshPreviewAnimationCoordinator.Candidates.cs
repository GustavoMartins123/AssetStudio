#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.Services.MeshPreview;

internal sealed partial class MeshPreviewAnimationCoordinator
{
    private sealed class LazyClipCandidateCoverage
    {
        public HashSet<string> AvatarIdsCoveredByMesh { get; } = new(StringComparer.Ordinal);
        public HashSet<string> AvatarIdsCoveredByModelGroup { get; } = new(StringComparer.Ordinal);
        public HashSet<string> MeshIdsCoveredByAvatar { get; } = new(StringComparer.Ordinal);
        public HashSet<string> MeshIdsCoveredByModelGroup { get; } = new(StringComparer.Ordinal);
        public HashSet<string> PreIndexedAvatarsMissingModelGroup { get; } = new(StringComparer.Ordinal);
        public bool HasCompletePreIndexedTarget { get; set; }
        public bool AddedClipLinkedCandidate { get; set; }
    }

    private sealed class LocalFallbackScanState
    {
        public HashSet<long> MatchedControllerPathIds { get; } = new();
        public HashSet<string> MatchedControllerAssetIds { get; } = new(StringComparer.Ordinal);
        public List<(SerializedFile File, long PathId, string AvatarId, int Overlap, bool SameFile)> ScoredAvatars { get; } = new();
        public HashSet<string> SeenAvatarIds { get; } = new(StringComparer.Ordinal);
        public SemanticAssetRelations Backfill { get; } = new();
        public bool DiscoveredAny { get; set; }
    }

    private List<AnimationClipTargetInfo> LoadAnimationClipTargetsForPreview(AnimationClip clip)
    {
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || clip.assetsFile == null || scanResult == null)
        {
            return new List<AnimationClipTargetInfo>();
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return new List<AnimationClipTargetInfo>();
        }

        // Read directly via WAL without blocking on full connections_completed so lazy_backfill and partial caches work immediately.
        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(scanResult);
        return Host.SqliteCache.LoadAnimationClipTargets(folderPath, signature, clipAssetId);
    }

    private Dictionary<string, List<ModelGroupMeshInfo>> LoadModelGroupMeshesByGroupIdsForPreview(IReadOnlyList<string> groupIds)
    {
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || scanResult == null || groupIds.Count == 0)
        {
            return new Dictionary<string, List<ModelGroupMeshInfo>>(StringComparer.Ordinal);
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return new Dictionary<string, List<ModelGroupMeshInfo>>(StringComparer.Ordinal);
        }

        var signature = Host.SqliteCache.GetFolderSignature(scanResult);
        return Host.SqliteCache.LoadModelGroupMeshesByGroupIds(folderPath, signature, groupIds);
    }

    private List<string> LoadAnimationClipAvatarAssetIdsForPreview(AnimationClip clip)
    {
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || clip.assetsFile == null || scanResult == null)
        {
            return new List<string>();
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return new List<string>();
        }

        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(scanResult);
        return Host.SqliteCache.LoadAnimationClipAvatarAssetIds(folderPath, signature, clipAssetId);
    }

    private List<string> LoadAnimationClipMeshAssetIdsForPreview(AnimationClip clip)
    {
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || clip.assetsFile == null || scanResult == null)
        {
            return new List<string>();
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return new List<string>();
        }

        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(scanResult);
        return Host.SqliteCache.LoadAnimationClipMeshAssetIds(folderPath, signature, clipAssetId);
    }

    public List<PreviewCandidateItem> BuildAnimationClipPreviewCandidates(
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
        var activePreviewAvatar = currentAvatarSnapshot ?? Host.CurrentPreviewAvatar;
        var activePreviewMesh = currentMeshSnapshot ?? Host.CurrentPreviewMesh;

        if (preferredAvatar != null
            || preferredMesh != null
            || !string.IsNullOrWhiteSpace(preferredAvatarId)
            || !string.IsNullOrWhiteSpace(preferredMeshId))
        {
            AddAnimationClipCandidate(
                candidates,
                seen,
                clip,
                preferredAvatar,
                preferredMesh,
                preferredAvatarId,
                preferredMeshId,
                "Selected");
        }

        AddCurrentPreviewFallbackCandidates(candidates, seen, clip, activePreviewAvatar, activePreviewMesh);

        if (Host.AssetsManager.LazyLoading)
        {
            PopulateLazyAnimationClipCandidates(candidates, seen, clip, cancellationToken);
        }
        else
        {
            PopulateEagerAnimationClipCandidates(candidates, seen, clip);
        }

        return candidates;
    }

    private void AddAnimationClipCandidate(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip,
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
        avatarId = !string.IsNullOrWhiteSpace(avatarId) ? avatarId : MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatar);
        meshId = !string.IsNullOrWhiteSpace(meshId) ? meshId : MeshPreviewGeometryHelpers.GetPreviewObjectKey(mesh);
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
                    ? _services.Coordinator.GetPreviewHandleName(avatarId!, "Avatar")
                    : string.Empty;
        meshName = !string.IsNullOrWhiteSpace(meshName)
            ? meshName
            : !string.IsNullOrWhiteSpace(mesh?.m_Name)
                ? mesh!.m_Name
                : !string.IsNullOrWhiteSpace(meshId)
                    ? _services.Coordinator.GetPreviewHandleName(meshId!, "Mesh")
                    : string.Empty;

        var label = BuildAnimationClipCandidateLabel(
            source,
            avatar,
            mesh,
            avatarId,
            meshId,
            avatarName,
            meshName,
            modelGroupId,
            modelGroupName,
            modelGroupMeshIds?.Count ?? 0);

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
            ModelGroupTransforms = modelGroupMeshInfos?.Select(m => m.TransformMatrix).ToArray() ?? Array.Empty<float[]?>(),
            ModelGroupMeshCount = modelGroupMeshIds?.Count ?? 0,
            ModelGroupConfidence = modelGroupConfidence,
            IsCurrentPreviewFallback = isCurrentPreviewFallback,
            Label = label
        });
    }

    private string BuildAnimationClipCandidateLabel(
        string source,
        Avatar? avatar,
        Mesh? mesh,
        string? avatarId,
        string? meshId,
        string avatarName,
        string meshName,
        string? modelGroupId,
        string? modelGroupName,
        int modelGroupPartCount)
    {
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
            label += $" (Mesh PathID: {Host.AssetsManager.ProjectIndex.GetHandle(meshId!)?.PathID.ToString(CultureInfo.InvariantCulture) ?? "?"})";
        }
        else if (avatar != null)
        {
            label += $" (Avatar PathID: {avatar.m_PathID})";
        }
        else if (!string.IsNullOrWhiteSpace(avatarId))
        {
            label += $" (Avatar PathID: {Host.AssetsManager.ProjectIndex.GetHandle(avatarId!)?.PathID.ToString(CultureInfo.InvariantCulture) ?? "?"})";
        }

        return label;
    }

    private void AddCurrentPreviewFallbackCandidates(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip,
        Avatar? activePreviewAvatar,
        Mesh? activePreviewMesh)
    {
        var isCurrentAvatarCompatible = activePreviewAvatar != null
            && IsAnimationClipCompatibleWithAvatar(clip, activePreviewAvatar);
        var isCurrentMeshCompatible = activePreviewMesh != null
            && (isCurrentAvatarCompatible
                || (activePreviewAvatar == null && IsAnimationClipCompatibleWithMesh(clip, activePreviewMesh)));

        if (activePreviewMesh != null && isCurrentMeshCompatible)
        {
            AddAnimationClipCandidate(
                candidates,
                seen,
                clip,
                activePreviewAvatar,
                activePreviewMesh,
                null,
                null,
                activePreviewAvatar != null ? "Current" : "Current mesh",
                isCurrentPreviewFallback: true);
        }

        if (activePreviewAvatar == null || !isCurrentAvatarCompatible)
        {
            return;
        }

        var addedCurrentMesh = false;
        List<Mesh>? currentMeshes = null;
        Mesh? cachedMesh = null;
        lock (Host.PreviewCacheLock)
        {
            if (Host.AvatarMeshesCache != null && Host.AvatarMeshesCache.TryGetValue(activePreviewAvatar, out var foundMeshes))
            {
                currentMeshes = new List<Mesh>(foundMeshes);
            }

            if (Host.AvatarMeshCache != null)
            {
                Host.AvatarMeshCache.TryGetValue(activePreviewAvatar, out cachedMesh);
            }
        }

        if (currentMeshes != null)
        {
            foreach (var mesh in currentMeshes)
            {
                AddAnimationClipCandidate(
                    candidates,
                    seen,
                    clip,
                    activePreviewAvatar,
                    mesh,
                    null,
                    null,
                    "Current avatar",
                    isCurrentPreviewFallback: true);
                addedCurrentMesh = true;
            }
        }

        if (!addedCurrentMesh && cachedMesh != null)
        {
            AddAnimationClipCandidate(
                candidates,
                seen,
                clip,
                activePreviewAvatar,
                cachedMesh,
                null,
                null,
                "Current avatar",
                isCurrentPreviewFallback: true);
            addedCurrentMesh = true;
        }

        if (!addedCurrentMesh)
        {
            AddAnimationClipCandidate(
                candidates,
                seen,
                clip,
                activePreviewAvatar,
                null,
                null,
                null,
                "Current avatar",
                isCurrentPreviewFallback: true);
        }
    }

    private void PopulateLazyAnimationClipCandidates(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip,
        CancellationToken cancellationToken)
    {
        var coverage = new LazyClipCandidateCoverage();

        PopulatePreIndexedClipTargets(candidates, seen, clip, coverage);
        EnrichPreIndexedAvatarsWithModelGroups(candidates, seen, clip, coverage);

        // Only run legacy multi-query fallback when AnimationClipTargets did not already provide a complete target.
        if (!coverage.HasCompletePreIndexedTarget && Host.CanUseLazySemanticRelationCache(Host.GetCurrentCacheFolderPath()))
        {
            PopulateLegacySemanticClipTargets(candidates, seen, clip, coverage);
        }

        // On-demand local-file fallback when connections are not built yet or SQLite returned 0 usable targets.
        if (!coverage.AddedClipLinkedCandidate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryAddLocalFallbackAnimationClipCandidates(
                clip,
                (avatar, mesh, avatarId, meshId, source) =>
                {
                    AddAnimationClipCandidate(candidates, seen, clip, avatar, mesh, avatarId, meshId, source);
                    if (!string.IsNullOrWhiteSpace(avatarId) && !string.IsNullOrWhiteSpace(meshId))
                    {
                        coverage.AvatarIdsCoveredByMesh.Add(avatarId);
                        coverage.MeshIdsCoveredByAvatar.Add(meshId);
                    }
                },
                cancellationToken);
        }

        PruneRedundantLazyAnimationClipCandidates(candidates, coverage);
    }

    private void PopulatePreIndexedClipTargets(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip,
        LazyClipCandidateCoverage coverage)
    {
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

        foreach (var target in preIndexedTargets)
        {
            if (TryAddPreIndexedModelGroupTarget(candidates, seen, clip, target, batchedGroupMeshes, coverage))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(target.AvatarAssetId) && string.IsNullOrWhiteSpace(target.MeshAssetId))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(target.AvatarAssetId)
                && !coverage.AvatarIdsCoveredByModelGroup.Contains(target.AvatarAssetId))
            {
                coverage.PreIndexedAvatarsMissingModelGroup.Add(target.AvatarAssetId);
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
                coverage.AvatarIdsCoveredByMesh.Add(target.AvatarAssetId);
                coverage.MeshIdsCoveredByAvatar.Add(target.MeshAssetId);
                coverage.HasCompletePreIndexedTarget = true;
            }

            AddAnimationClipCandidate(
                candidates,
                seen,
                clip,
                null,
                null,
                target.AvatarAssetId,
                target.MeshAssetId,
                relationSource,
                !string.IsNullOrWhiteSpace(target.AvatarName) ? target.AvatarName : null,
                !string.IsNullOrWhiteSpace(target.MeshName) ? target.MeshName : null);
            coverage.AddedClipLinkedCandidate = true;
        }
    }

    private bool TryAddPreIndexedModelGroupTarget(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip,
        AnimationClipTargetInfo target,
        Dictionary<string, List<ModelGroupMeshInfo>> batchedGroupMeshes,
        LazyClipCandidateCoverage coverage)
    {
        if (string.IsNullOrWhiteSpace(target.ModelGroupId))
        {
            return false;
        }

        batchedGroupMeshes.TryGetValue(target.ModelGroupId, out var groupMeshes);
        groupMeshes ??= new List<ModelGroupMeshInfo>();
        var representative = MeshPreviewModelGroupService.SelectRepresentativeModelGroupMesh(groupMeshes);
        var repMeshId = representative?.MeshAssetId ?? target.MeshAssetId;
        if (string.IsNullOrWhiteSpace(repMeshId))
        {
            return false;
        }

        var meshIds = groupMeshes
            .Select(mesh => mesh.MeshAssetId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToArray();
        foreach (var meshId in meshIds)
        {
            coverage.MeshIdsCoveredByModelGroup.Add(meshId);
        }

        if (!string.IsNullOrWhiteSpace(target.AvatarAssetId))
        {
            coverage.AvatarIdsCoveredByModelGroup.Add(target.AvatarAssetId);
            coverage.AvatarIdsCoveredByMesh.Add(target.AvatarAssetId);
            coverage.MeshIdsCoveredByAvatar.Add(repMeshId);
        }

        var groupName = !string.IsNullOrWhiteSpace(target.ModelGroupName)
            ? target.ModelGroupName
            : _services.Coordinator.GetPreviewHandleName(repMeshId, "Model");
        var meshName = !string.IsNullOrWhiteSpace(representative?.MeshName)
            ? representative!.MeshName
            : !string.IsNullOrWhiteSpace(target.MeshName)
                ? target.MeshName
                : _services.Coordinator.GetPreviewHandleName(repMeshId, "Mesh");
        var avatarName = !string.IsNullOrWhiteSpace(target.AvatarName)
            ? target.AvatarName
            : !string.IsNullOrWhiteSpace(target.AvatarAssetId)
                ? _services.Coordinator.GetPreviewHandleName(target.AvatarAssetId, "Avatar")
                : string.Empty;

        AddAnimationClipCandidate(
            candidates,
            seen,
            clip,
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
        coverage.AddedClipLinkedCandidate = true;
        coverage.HasCompletePreIndexedTarget = true;
        return true;
    }

    private void EnrichPreIndexedAvatarsWithModelGroups(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip,
        LazyClipCandidateCoverage coverage)
    {
        // Enrich pre-indexed Avatar targets that lacked ModelGroupId so AnimationClip preview & export use the full multi-part ModelGroup.
        if (coverage.PreIndexedAvatarsMissingModelGroup.Count == 0)
        {
            return;
        }

        var missingIds = coverage.PreIndexedAvatarsMissingModelGroup
            .Where(id => !coverage.AvatarIdsCoveredByModelGroup.Contains(id))
            .ToList();
        if (missingIds.Count == 0)
        {
            return;
        }

        var extraGroupsByAvatar = _services.ModelGroup.LoadModelGroupsByAvatarIdsForPreview(missingIds);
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
                AddModelGroupCandidateForAvatar(
                    candidates,
                    seen,
                    clip,
                    avatarId,
                    group,
                    extraGroupMeshes,
                    coverage,
                    markMeshCoverage: false);
            }
        }
    }

    private void PopulateLegacySemanticClipTargets(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip,
        LazyClipCandidateCoverage coverage)
    {
        var avatarIds = LoadAnimationClipAvatarAssetIdsForPreview(clip);
        var avatarMeshIdsByAvatarId = _services.RigAndAvatar.LoadAvatarMeshAssetIdsByAvatarIdsForPreview(avatarIds);
        var modelGroupsByAvatarId = _services.ModelGroup.LoadModelGroupsByAvatarIdsForPreview(avatarIds);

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
                    AddModelGroupCandidateForAvatar(
                        candidates,
                        seen,
                        clip,
                        avatarId,
                        group,
                        legacyBatchedGroupMeshes,
                        coverage,
                        markMeshCoverage: true);
                }

                if (coverage.AvatarIdsCoveredByModelGroup.Contains(avatarId))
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

                    coverage.MeshIdsCoveredByAvatar.Add(meshId);
                    coverage.AvatarIdsCoveredByMesh.Add(avatarId);
                    AddAnimationClipCandidate(
                        candidates,
                        seen,
                        clip,
                        null,
                        null,
                        avatarId,
                        meshId,
                        "Avatar relation",
                        _services.Coordinator.GetPreviewHandleName(avatarId, "Avatar"),
                        _services.Coordinator.GetPreviewHandleName(meshId, "Mesh"));
                    coverage.AddedClipLinkedCandidate = true;
                }

                continue;
            }

            AddAnimationClipCandidate(
                candidates,
                seen,
                clip,
                null,
                null,
                avatarId,
                null,
                "Avatar relation",
                _services.Coordinator.GetPreviewHandleName(avatarId, "Avatar"));
            coverage.AddedClipLinkedCandidate = true;
        }

        foreach (var meshId in LoadAnimationClipMeshAssetIdsForPreview(clip))
        {
            if (coverage.MeshIdsCoveredByAvatar.Contains(meshId) || coverage.MeshIdsCoveredByModelGroup.Contains(meshId))
            {
                continue;
            }

            AddAnimationClipCandidate(
                candidates,
                seen,
                clip,
                null,
                null,
                null,
                meshId,
                "Animator mesh",
                meshName: _services.Coordinator.GetPreviewHandleName(meshId, "Mesh"));
            coverage.AddedClipLinkedCandidate = true;
        }
    }

    private void AddModelGroupCandidateForAvatar(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip,
        string avatarId,
        ModelGroupInfo group,
        Dictionary<string, List<ModelGroupMeshInfo>> groupMeshesMap,
        LazyClipCandidateCoverage coverage,
        bool markMeshCoverage)
    {
        groupMeshesMap.TryGetValue(group.GroupId, out var groupMeshes);
        groupMeshes ??= new List<ModelGroupMeshInfo>();
        var representative = MeshPreviewModelGroupService.SelectRepresentativeModelGroupMesh(groupMeshes);
        if (representative == null)
        {
            return;
        }

        var meshIds = groupMeshes
            .Select(mesh => mesh.MeshAssetId)
            .Where(meshId => !string.IsNullOrWhiteSpace(meshId))
            .ToArray();
        if (markMeshCoverage)
        {
            foreach (var meshId in meshIds)
            {
                coverage.MeshIdsCoveredByModelGroup.Add(meshId);
            }

            coverage.AvatarIdsCoveredByMesh.Add(avatarId);
            coverage.MeshIdsCoveredByAvatar.Add(representative.MeshAssetId);
        }

        var groupName = !string.IsNullOrWhiteSpace(group.GroupName)
            ? group.GroupName
            : !string.IsNullOrWhiteSpace(group.RootGameObjectName)
                ? group.RootGameObjectName
                : _services.Coordinator.GetPreviewHandleName(representative.MeshAssetId, "Model");
        var meshName = !string.IsNullOrWhiteSpace(representative.MeshName)
            ? representative.MeshName
            : _services.Coordinator.GetPreviewHandleName(representative.MeshAssetId, "Mesh");

        AddAnimationClipCandidate(
            candidates,
            seen,
            clip,
            null,
            null,
            avatarId,
            representative.MeshAssetId,
            "Model group",
            _services.Coordinator.GetPreviewHandleName(avatarId, "Avatar"),
            meshName,
            group.GroupId,
            groupName,
            meshIds,
            groupMeshes,
            group.Confidence);
        coverage.AvatarIdsCoveredByModelGroup.Add(avatarId);
        coverage.AddedClipLinkedCandidate = true;
    }

    private static void PruneRedundantLazyAnimationClipCandidates(
        List<PreviewCandidateItem> candidates,
        LazyClipCandidateCoverage coverage)
    {
        if (coverage.MeshIdsCoveredByAvatar.Count == 0)
        {
            return;
        }

        candidates.RemoveAll(candidate =>
            (string.IsNullOrWhiteSpace(candidate.AvatarId)
                && candidate.Avatar == null
                && !string.IsNullOrWhiteSpace(candidate.MeshId)
                && (coverage.MeshIdsCoveredByAvatar.Contains(candidate.MeshId)
                    || coverage.MeshIdsCoveredByModelGroup.Contains(candidate.MeshId)))
            || (!string.IsNullOrWhiteSpace(candidate.AvatarId)
                && candidate.Mesh == null
                && string.IsNullOrWhiteSpace(candidate.MeshId)
                && coverage.AvatarIdsCoveredByMesh.Contains(candidate.AvatarId))
            || (!string.IsNullOrWhiteSpace(candidate.AvatarId)
                && candidate.Mesh == null
                && !string.IsNullOrWhiteSpace(candidate.MeshId)
                && !candidate.IsModelGroup
                && coverage.AvatarIdsCoveredByModelGroup.Contains(candidate.AvatarId)
                && coverage.MeshIdsCoveredByModelGroup.Contains(candidate.MeshId)));
    }

    private void PopulateEagerAnimationClipCandidates(
        List<PreviewCandidateItem> candidates,
        HashSet<string> seen,
        AnimationClip clip)
    {
        foreach (var candidateAvatar in FindCandidateAvatarsForAnimationClip(clip))
        {
            var eagerGroups = _services.ModelGroup.BuildEagerAvatarModelGroups(candidateAvatar);
            if (eagerGroups.Count > 0)
            {
                foreach (var eagerGroup in eagerGroups)
                {
                    var rep = MeshPreviewModelGroupService.SelectRepresentativeModelGroupMesh(eagerGroup.Meshes);
                    var repMesh = rep != null
                        ? eagerGroup.ResolvedMeshes.FirstOrDefault(m => string.Equals(MeshPreviewGeometryHelpers.GetPreviewObjectKey(m), rep.MeshAssetId, StringComparison.Ordinal))
                        : eagerGroup.ResolvedMeshes.FirstOrDefault();
                    var meshIds = eagerGroup.Meshes
                        .Select(m => m.MeshAssetId)
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .ToArray();
                    AddAnimationClipCandidate(
                        candidates,
                        seen,
                        clip,
                        candidateAvatar,
                        repMesh,
                        MeshPreviewGeometryHelpers.GetPreviewObjectKey(candidateAvatar),
                        rep?.MeshAssetId ?? MeshPreviewGeometryHelpers.GetPreviewObjectKey(repMesh),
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

            var meshes = _services.RigAndAvatar.FindMeshesForAvatar(candidateAvatar);
            if (meshes.Count == 0)
            {
                AddAnimationClipCandidate(candidates, seen, clip, candidateAvatar, null, null, null, "Avatar relation");
                continue;
            }

            foreach (var mesh in meshes)
            {
                AddAnimationClipCandidate(candidates, seen, clip, candidateAvatar, mesh, null, null, "Avatar relation");
            }
        }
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

            var clipId = MeshPreviewGeometryHelpers.GetPreviewObjectKey(clip);
            var clipBindings = SemanticGraphService.GetTransformBindingPathsBackground(clip);
            var scanState = new LocalFallbackScanState();

            using var localReader = sourceFile.reader.Clone();

            // Pass A (zero-limit, zero-retention streaming): scan 100% of AnimatorController,
            // AnimatorOverrideController, Animation, and Avatar in clip.assetsFile sorted by byteStart.
            ScanSourceFileLocalFallbackPassA(clip, clipId, clipBindings, sourceFile, localReader, scanState, addCandidate, cancellationToken);

            // Also inspect already-materialized controllers & avatars in other loaded files (using SnapshotObjects()).
            var otherLoadedFiles = _services.Dependencies.GetLoadedFilesSnapshot()
                .Where(loadedFile => loadedFile != null && !ReferenceEquals(loadedFile, sourceFile))
                .ToList();
            ScanOtherLoadedFilesLocalFallback(clip, clipId, clipBindings, otherLoadedFiles, scanState, cancellationToken);

            // Pass B (only if controllers matched): stream 100% of Animator objects ephemerally,
            // resolving ONLY matched animators' m_GameObject -> SkinnedMeshRenderer / Avatar on demand.
            if (scanState.MatchedControllerPathIds.Count > 0 || scanState.MatchedControllerAssetIds.Count > 0)
            {
                ScanMatchedControllersPassB(
                    clipId,
                    sourceFile,
                    localReader,
                    otherLoadedFiles,
                    scanState,
                    addCandidate,
                    cancellationToken);
            }

            // Emit top Avatar bone-hash matches discovered during Pass A (materializing ONLY the top <= 4 winners).
            if (scanState.ScoredAvatars.Count > 0)
            {
                EmitTopLocalAvatarMatches(
                    clipId,
                    clipBindings,
                    sourceFile,
                    localReader,
                    scanState,
                    addCandidate,
                    cancellationToken);
            }

            // Pass C (ONLY if no controller/legacy or avatar matched): stream 100% of SkinnedMeshRenderer
            // objects ephemerally and resolve ONLY their bone transforms on demand.
            if (!scanState.DiscoveredAny && scanState.ScoredAvatars.Count == 0 && clipBindings.Count > 0)
            {
                ScanSmrTransformRigsPassC(
                    clipId,
                    clipBindings,
                    sourceFile,
                    localReader,
                    otherLoadedFiles,
                    scanState.Backfill,
                    addCandidate,
                    cancellationToken);
            }

            if (scanState.Backfill.HasRelations)
            {
                _services.Dependencies.EnqueueLazySemanticRelationsBackfill(scanState.Backfill);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Host.LogWarning($"Local animation fallback failed for {clip.m_Name}: {ex.Message}");
        }
    }

    private static string? FindFirstSubtreeMeshAssetIdEphemeral(
        SerializedFile file,
        FileReader reader,
        long rootGoPathId,
        CancellationToken token)
    {
        if (file?.ObjectInfoDic == null || rootGoPathId == 0)
        {
            return null;
        }

        var rootGo = MeshPreviewDependencyService.ReadEphemeralLocalObject<GameObject>(
            file,
            reader,
            rootGoPathId,
            ClassIDType.GameObject,
            useLightweight: false);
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

        string? bestFallback = null;
        var directSmr = CheckGameObjectForSubtreeMeshEphemeral(file, reader, rootGo, out var rootFallback);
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
            var tr = MeshPreviewDependencyService.ReadEphemeralLocalObject<Transform>(
                file,
                reader,
                trPathId,
                expectedType: null,
                useLightweight: false);
            if (tr == null)
            {
                continue;
            }

            if (trPathId != startTrPathId && tr.m_GameObject != null && !tr.m_GameObject.IsNull && tr.m_GameObject.m_FileID == 0)
            {
                var childGo = MeshPreviewDependencyService.ReadEphemeralLocalObject<GameObject>(
                    file,
                    reader,
                    tr.m_GameObject.m_PathID,
                    ClassIDType.GameObject,
                    useLightweight: false);
                var smrMesh = CheckGameObjectForSubtreeMeshEphemeral(file, reader, childGo, out var childFallback);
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

    private static string? CheckGameObjectForSubtreeMeshEphemeral(
        SerializedFile file,
        FileReader reader,
        GameObject? go,
        out string? fallbackMeshFilterMeshId)
    {
        fallbackMeshFilterMeshId = null;
        if (go?.m_Components == null || file.ObjectInfoDic == null)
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
                if (MeshPreviewDependencyService.ReadEphemeralObject(file, reader, compInfo, useLightweight: true) is SkinnedMeshRenderer smr
                    && smr.m_Mesh != null
                    && !smr.m_Mesh.IsNull)
                {
                    var smrMeshId = smr.m_Mesh.m_FileID == 0
                        ? AssetHandle.BuildUniqueID(file, smr.m_Mesh.m_PathID)
                        : SemanticGraphService.GetSemanticAssetIdFromPPtr(file, smr.m_Mesh, ClassIDType.Mesh);
                    if (!string.IsNullOrWhiteSpace(smrMeshId))
                    {
                        return smrMeshId;
                    }
                }
            }
            else if (compType == ClassIDType.MeshFilter && fallbackMeshFilterMeshId == null)
            {
                if (MeshPreviewDependencyService.ReadEphemeralObject(file, reader, compInfo, useLightweight: false) is MeshFilter mf
                    && mf.m_Mesh != null
                    && !mf.m_Mesh.IsNull)
                {
                    var mfMeshId = mf.m_Mesh.m_FileID == 0
                        ? AssetHandle.BuildUniqueID(file, mf.m_Mesh.m_PathID)
                        : SemanticGraphService.GetSemanticAssetIdFromPPtr(file, mf.m_Mesh, ClassIDType.Mesh);
                    if (!string.IsNullOrWhiteSpace(mfMeshId))
                    {
                        fallbackMeshFilterMeshId = mfMeshId;
                    }
                }
            }
        }

        return null;
    }

    private static void ScoreLocalAvatarCandidate(
        AnimationClip clip,
        HashSet<uint> clipBindings,
        Avatar avatar,
        SerializedFile ownerFile,
        bool sameFile,
        LocalFallbackScanState scanState)
    {
        if (clipBindings.Count == 0 || avatar == null || ownerFile == null)
        {
            return;
        }

        var avatarId = AssetHandle.BuildUniqueID(ownerFile, avatar.m_PathID);
        if (string.IsNullOrWhiteSpace(avatarId) || !scanState.SeenAvatarIds.Add(avatarId))
        {
            return;
        }

        var rigHashes = clip.m_Legacy
            ? SemanticGraphService.ExtractAvatarRigBoneHashes(avatar)
            : SemanticGraphService.ExtractAvatarBindingPathHashes(avatar);
        if (rigHashes.Count == 0)
        {
            return;
        }

        var overlap = clipBindings.Count(rigHashes.Contains);
        if (SemanticGraphService.IsStrongAnimationAvatarMatch(clipBindings.Count, overlap))
        {
            scanState.ScoredAvatars.Add((ownerFile, avatar.m_PathID, avatarId, overlap, sameFile));
        }
    }

    private static void ScanSourceFileLocalFallbackPassA(
        AnimationClip clip,
        string clipId,
        HashSet<uint> clipBindings,
        SerializedFile sourceFile,
        FileReader localReader,
        LocalFallbackScanState scanState,
        Action<Avatar?, Mesh?, string?, string?, string> addCandidate,
        CancellationToken cancellationToken)
    {
        var passAInfos = MeshPreviewDependencyService.CollectOffsetSortedObjectInfos(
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
            var obj = MeshPreviewDependencyService.ReadEphemeralObject(sourceFile, localReader, info, useLightweight: true);
            if (obj is AnimatorController ctrl)
            {
                if (DoesAnimatorControllerMatchClip(sourceFile, ctrl, clip, clipId))
                {
                    scanState.MatchedControllerPathIds.Add(info.m_PathID);
                    scanState.MatchedControllerAssetIds.Add(AssetHandle.BuildUniqueID(sourceFile, info.m_PathID));
                }
            }
            else if (obj is AnimatorOverrideController aoc)
            {
                if (DoesAnimatorOverrideControllerMatchClip(sourceFile, aoc, clip, clipId))
                {
                    scanState.MatchedControllerPathIds.Add(info.m_PathID);
                    scanState.MatchedControllerAssetIds.Add(AssetHandle.BuildUniqueID(sourceFile, info.m_PathID));
                }
            }
            else if (obj is Animation legacyAnim)
            {
                ProcessLegacyAnimationPassAMatch(
                    clip,
                    clipId,
                    sourceFile,
                    localReader,
                    info,
                    legacyAnim,
                    scanState,
                    addCandidate,
                    cancellationToken);
            }
            else if (obj is Avatar avatar)
            {
                ScoreLocalAvatarCandidate(clip, clipBindings, avatar, sourceFile, sameFile: true, scanState);
            }
        }
    }

    private static bool DoesAnimatorControllerMatchClip(
        SerializedFile file,
        AnimatorController ctrl,
        AnimationClip clip,
        string clipId)
    {
        var clips = ctrl.m_AnimationClips;
        if (clips == null)
        {
            return false;
        }

        for (int c = 0; c < clips.Length; c++)
        {
            var clipPtr = clips[c];
            if (clipPtr != null
                && !clipPtr.IsNull
                && MeshPreviewDependencyService.TryPPtrMatchTarget(file, clipPtr.m_FileID, clipPtr.m_PathID, clip, clipId))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DoesAnimatorOverrideControllerMatchClip(
        SerializedFile file,
        AnimatorOverrideController aoc,
        AnimationClip clip,
        string clipId)
    {
        var overrides = aoc.m_Clips;
        if (overrides == null)
        {
            return false;
        }

        for (int c = 0; c < overrides.Length; c++)
        {
            var ov = overrides[c];
            if (ov == null)
            {
                continue;
            }

            bool matchesOriginal = ov.m_OriginalClip != null
                && !ov.m_OriginalClip.IsNull
                && MeshPreviewDependencyService.TryPPtrMatchTarget(file, ov.m_OriginalClip.m_FileID, ov.m_OriginalClip.m_PathID, clip, clipId);
            bool matchesOverride = ov.m_OverrideClip != null
                && !ov.m_OverrideClip.IsNull
                && MeshPreviewDependencyService.TryPPtrMatchTarget(file, ov.m_OverrideClip.m_FileID, ov.m_OverrideClip.m_PathID, clip, clipId);
            if (matchesOriginal || matchesOverride)
            {
                return true;
            }
        }

        return false;
    }

    private static void ProcessLegacyAnimationPassAMatch(
        AnimationClip clip,
        string clipId,
        SerializedFile sourceFile,
        FileReader localReader,
        ObjectInfo info,
        Animation legacyAnim,
        LocalFallbackScanState scanState,
        Action<Avatar?, Mesh?, string?, string?, string> addCandidate,
        CancellationToken cancellationToken)
    {
        var anims = legacyAnim.m_Animations;
        bool matchesClip = false;
        if (anims != null)
        {
            for (int a = 0; a < anims.Length; a++)
            {
                var animPtr = anims[a];
                if (animPtr != null
                    && !animPtr.IsNull
                    && MeshPreviewDependencyService.TryPPtrMatchTarget(sourceFile, animPtr.m_FileID, animPtr.m_PathID, clip, clipId))
                {
                    matchesClip = true;
                    break;
                }
            }
        }

        if (!matchesClip || legacyAnim.m_GameObject == null || legacyAnim.m_GameObject.IsNull || legacyAnim.m_GameObject.m_FileID != 0)
        {
            return;
        }

        var foundMeshId = FindFirstSubtreeMeshAssetIdEphemeral(sourceFile, localReader, legacyAnim.m_GameObject.m_PathID, cancellationToken);
        if (!string.IsNullOrWhiteSpace(foundMeshId))
        {
            addCandidate(null, null, string.Empty, foundMeshId, "Local rig");
            scanState.Backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                clipId,
                AssetHandle.BuildUniqueID(sourceFile, info.m_PathID),
                string.Empty,
                foundMeshId,
                string.Empty,
                "LegacyAnimation",
                9000));
            scanState.DiscoveredAny = true;
        }
    }

    private static void ScanOtherLoadedFilesLocalFallback(
        AnimationClip clip,
        string clipId,
        HashSet<uint> clipBindings,
        List<SerializedFile> otherLoadedFiles,
        LocalFallbackScanState scanState,
        CancellationToken cancellationToken)
    {
        foreach (var otherFile in otherLoadedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = otherFile.SnapshotObjects();
            for (int i = 0; i < snapshot.Length; i++)
            {
                var obj = snapshot[i];
                if (obj is Avatar otherAvatar)
                {
                    ScoreLocalAvatarCandidate(clip, clipBindings, otherAvatar, otherFile, sameFile: false, scanState);
                }
                else if (obj is AnimatorController otherCtrl && DoesAnimatorControllerMatchClip(otherFile, otherCtrl, clip, clipId))
                {
                    scanState.MatchedControllerAssetIds.Add(AssetHandle.BuildUniqueID(otherFile, otherCtrl.m_PathID));
                }
                else if (obj is AnimatorOverrideController otherAoc && DoesAnimatorOverrideControllerMatchClip(otherFile, otherAoc, clip, clipId))
                {
                    scanState.MatchedControllerAssetIds.Add(AssetHandle.BuildUniqueID(otherFile, otherAoc.m_PathID));
                }
            }
        }
    }

    private static bool DoesAnimatorMatchMatchedControllers(
        SerializedFile sourceFile,
        SerializedFile animFile,
        Animator animator,
        LocalFallbackScanState scanState)
    {
        if (animator.m_Controller == null || animator.m_Controller.IsNull)
        {
            return false;
        }

        if (animator.m_Controller.m_FileID == 0
            && ReferenceEquals(animFile, sourceFile)
            && scanState.MatchedControllerPathIds.Contains(animator.m_Controller.m_PathID))
        {
            return true;
        }

        var ctrlId = animator.m_Controller.m_FileID == 0
            ? AssetHandle.BuildUniqueID(animFile, animator.m_Controller.m_PathID)
            : SemanticGraphService.GetSemanticAssetIdFromPPtr(animFile, animator.m_Controller, ClassIDType.RuntimeAnimatorController);
        return !string.IsNullOrWhiteSpace(ctrlId) && scanState.MatchedControllerAssetIds.Contains(ctrlId);
    }

    private static void ScanMatchedControllersPassB(
        string clipId,
        SerializedFile sourceFile,
        FileReader localReader,
        List<SerializedFile> otherLoadedFiles,
        LocalFallbackScanState scanState,
        Action<Avatar?, Mesh?, string?, string?, string> addCandidate,
        CancellationToken cancellationToken)
    {
        ScanSourceFileAnimatorsPassB(clipId, sourceFile, localReader, scanState, addCandidate, cancellationToken);
        foreach (var otherFile in otherLoadedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanOtherFileAnimatorsPassB(clipId, sourceFile, otherFile, scanState, addCandidate, cancellationToken);
        }
    }

    private static void ScanSourceFileAnimatorsPassB(
        string clipId,
        SerializedFile sourceFile,
        FileReader localReader,
        LocalFallbackScanState scanState,
        Action<Avatar?, Mesh?, string?, string?, string> addCandidate,
        CancellationToken cancellationToken)
    {
        var animatorInfos = MeshPreviewDependencyService.CollectOffsetSortedObjectInfos(sourceFile, static t => t == ClassIDType.Animator);
        for (int i = 0; i < animatorInfos.Count; i++)
        {
            if ((i & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var info = animatorInfos[i];
            if (MeshPreviewDependencyService.ReadEphemeralObject(sourceFile, localReader, info, useLightweight: false) is not Animator animator)
            {
                continue;
            }

            if (!DoesAnimatorMatchMatchedControllers(sourceFile, sourceFile, animator, scanState))
            {
                continue;
            }

            var avatarId = ResolveAnimatorAvatarAssetId(sourceFile, animator);
            var meshId = animator.m_GameObject != null && !animator.m_GameObject.IsNull && animator.m_GameObject.m_FileID == 0
                ? FindFirstSubtreeMeshAssetIdEphemeral(sourceFile, localReader, animator.m_GameObject.m_PathID, cancellationToken) ?? string.Empty
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(avatarId) || !string.IsNullOrWhiteSpace(meshId))
            {
                var animatorId = AssetHandle.BuildUniqueID(sourceFile, info.m_PathID);
                addCandidate(null, null, avatarId, meshId, "Local controller");
                scanState.Backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                    clipId,
                    animatorId,
                    avatarId,
                    meshId,
                    string.Empty,
                    "AnimatorController",
                    9500));
                scanState.DiscoveredAny = true;
            }
        }
    }

    private static void ScanOtherFileAnimatorsPassB(
        string clipId,
        SerializedFile sourceFile,
        SerializedFile otherFile,
        LocalFallbackScanState scanState,
        Action<Avatar?, Mesh?, string?, string?, string> addCandidate,
        CancellationToken cancellationToken)
    {
        var snapshot = otherFile.SnapshotObjects();
        FileReader? otherReader = null;
        try
        {
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (snapshot[i] is not Animator otherAnimator
                    || !DoesAnimatorMatchMatchedControllers(sourceFile, otherFile, otherAnimator, scanState))
                {
                    continue;
                }

                var avatarId = ResolveAnimatorAvatarAssetId(otherFile, otherAnimator);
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
                    scanState.Backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                        clipId,
                        animatorId,
                        avatarId,
                        meshId,
                        string.Empty,
                        "AnimatorController",
                        9500));
                    scanState.DiscoveredAny = true;
                }
            }
        }
        finally
        {
            otherReader?.Dispose();
        }
    }

    private static string ResolveAnimatorAvatarAssetId(SerializedFile animFile, Animator animator)
    {
        if (animator.m_Avatar == null || animator.m_Avatar.IsNull)
        {
            return string.Empty;
        }

        return animator.m_Avatar.m_FileID == 0
            ? AssetHandle.BuildUniqueID(animFile, animator.m_Avatar.m_PathID)
            : SemanticGraphService.GetSemanticAssetIdFromPPtr(animFile, animator.m_Avatar, ClassIDType.Avatar);
    }

    private void EmitTopLocalAvatarMatches(
        string clipId,
        HashSet<uint> clipBindings,
        SerializedFile sourceFile,
        FileReader localReader,
        LocalFallbackScanState scanState,
        Action<Avatar?, Mesh?, string?, string?, string> addCandidate,
        CancellationToken cancellationToken)
    {
        var bestOverlap = scanState.ScoredAvatars.Max(m => m.Overlap);
        var topAvatarMatches = scanState.ScoredAvatars
            .Where(m => m.Overlap >= Math.Max(6, bestOverlap / 2))
            .OrderByDescending(m => m.Overlap)
            .ThenByDescending(m => m.SameFile)
            .Take(4)
            .ToList();

        var targetAvatarIds = new HashSet<string>(topAvatarMatches.Select(m => m.AvatarId), StringComparer.Ordinal);
        var meshByAvatarId = MapLocalAnimatorSubtreeMeshesByAvatarId(sourceFile, localReader, targetAvatarIds, cancellationToken);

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
                var avHandle = Host.AssetsManager.ProjectIndex?.GetHandle(match.File, match.PathId)
                    ?? Host.AssetsManager.ProjectIndex?.GetHandle(match.AvatarId);
                if (avHandle != null)
                {
                    if (avHandle.SourceFile?.reader == null)
                    {
                        avHandle.SourceFile = match.File;
                    }

                    var readerToUse = ReferenceEquals(avHandle.SourceFile, sourceFile) ? localReader : null;
                    resolvedAvatar = Host.AssetsManager.ResolveHandle(avHandle, readerToUse) as Avatar;
                }
            }

            meshByAvatarId.TryGetValue(match.AvatarId, out var avatarMeshId);
            avatarMeshId ??= string.Empty;

            addCandidate(resolvedAvatar, null, match.AvatarId, avatarMeshId, "Local bone match");
            scanState.Backfill.AnimationClipTargets.Add(new SemanticAnimationClipTargetRelation(
                clipId,
                string.Empty,
                match.AvatarId,
                avatarMeshId,
                string.Empty,
                "BoneHashMatch",
                match.Overlap * 100,
                match.Overlap,
                clipBindings.Count));
            scanState.DiscoveredAny = true;
        }
    }

    private static Dictionary<string, string> MapLocalAnimatorSubtreeMeshesByAvatarId(
        SerializedFile sourceFile,
        FileReader localReader,
        HashSet<string> targetAvatarIds,
        CancellationToken cancellationToken)
    {
        // Stream Animator objects in sourceFile once to pair any top-4 local avatars with their subtree Mesh.
        var meshByAvatarId = new Dictionary<string, string>(StringComparer.Ordinal);
        var localAnimatorInfos = MeshPreviewDependencyService.CollectOffsetSortedObjectInfos(sourceFile, static t => t == ClassIDType.Animator);
        for (int i = 0; i < localAnimatorInfos.Count && meshByAvatarId.Count < targetAvatarIds.Count; i++)
        {
            if ((i & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (MeshPreviewDependencyService.ReadEphemeralObject(sourceFile, localReader, localAnimatorInfos[i], useLightweight: false) is not Animator anim
                || anim.m_Avatar == null
                || anim.m_Avatar.IsNull)
            {
                continue;
            }

            var animAvatarId = ResolveAnimatorAvatarAssetId(sourceFile, anim);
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

        return meshByAvatarId;
    }

    private static void ScanSmrTransformRigsPassC(
        string clipId,
        HashSet<uint> clipBindings,
        SerializedFile sourceFile,
        FileReader localReader,
        List<SerializedFile> otherLoadedFiles,
        SemanticAssetRelations backfill,
        Action<Avatar?, Mesh?, string?, string?, string> addCandidate,
        CancellationToken cancellationToken)
    {
        var scoredRenderers = new List<(string MeshId, int Overlap, bool SameFile)>();
        var seenMeshKeys = new HashSet<string>(StringComparer.Ordinal);

        ScanFileSmrTransformRigs(sourceFile, localReader, sameFile: true, clipBindings, seenMeshKeys, scoredRenderers, cancellationToken);
        foreach (var otherFile in otherLoadedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanFileSmrTransformRigs(otherFile, reader: null, sameFile: false, clipBindings, seenMeshKeys, scoredRenderers, cancellationToken);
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

    private static void ScanFileSmrTransformRigs(
        SerializedFile file,
        FileReader? reader,
        bool sameFile,
        HashSet<uint> clipBindings,
        HashSet<string> seenMeshKeys,
        List<(string MeshId, int Overlap, bool SameFile)> scoredRenderers,
        CancellationToken cancellationToken)
    {
        if (file?.ObjectInfoDic == null)
        {
            return;
        }

        // Small per-file ephemeral metadata cache for visited Transform nodes (never retains AssetStudio.Object).
        var transformMetaCache = new Dictionary<long, (long FatherPathId, string GoName, bool HasAnimator)>();

        if (sameFile && reader != null)
        {
            var smrInfos = MeshPreviewDependencyService.CollectOffsetSortedObjectInfos(file, static t => t == ClassIDType.SkinnedMeshRenderer);
            for (int i = 0; i < smrInfos.Count; i++)
            {
                if ((i & 0x3F) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (MeshPreviewDependencyService.ReadEphemeralObject(file, reader, smrInfos[i], useLightweight: true) is SkinnedMeshRenderer smr)
                {
                    EvaluateSmrTransformRigOverlap(file, smr, reader, sameFile, clipBindings, seenMeshKeys, transformMetaCache, scoredRenderers);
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
                    EvaluateSmrTransformRigOverlap(file, smr, activeReader: null, sameFile, clipBindings, seenMeshKeys, transformMetaCache, scoredRenderers);
                }
            }
        }
    }

    private static bool TryGetEphemeralTransformMeta(
        SerializedFile file,
        long trPathId,
        FileReader? activeReader,
        Dictionary<long, (long FatherPathId, string GoName, bool HasAnimator)> transformMetaCache,
        out (long FatherPathId, string GoName, bool HasAnimator) meta)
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
            tr = MeshPreviewDependencyService.ReadEphemeralLocalObject<Transform>(
                file,
                activeReader,
                trPathId,
                expectedType: null,
                useLightweight: false);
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
                go = MeshPreviewDependencyService.ReadEphemeralLocalObject<GameObject>(
                    file,
                    activeReader,
                    tr.m_GameObject.m_PathID,
                    ClassIDType.GameObject,
                    useLightweight: false);
            }

            if (go != null)
            {
                goName = go.m_Name ?? string.Empty;
                if (go.m_Components != null && file.ObjectInfoDic != null)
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

    private static void EvaluateSmrTransformRigOverlap(
        SerializedFile file,
        SkinnedMeshRenderer smr,
        FileReader? activeReader,
        bool sameFile,
        HashSet<uint> clipBindings,
        HashSet<string> seenMeshKeys,
        Dictionary<long, (long FatherPathId, string GoName, bool HasAnimator)> transformMetaCache,
        List<(string MeshId, int Overlap, bool SameFile)> scoredRenderers)
    {
        if (smr.m_Bones == null || smr.m_Bones.Length == 0 || smr.m_Mesh == null || smr.m_Mesh.IsNull)
        {
            return;
        }

        var smrMeshId = smr.m_Mesh.m_FileID == 0
            ? AssetHandle.BuildUniqueID(file, smr.m_Mesh.m_PathID)
            : SemanticGraphService.GetSemanticAssetIdFromPPtr(file, smr.m_Mesh, ClassIDType.Mesh);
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
                if (!TryGetEphemeralTransformMeta(file, curId, activeReader, transformMetaCache, out var meta))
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

            CollectTransformPathHashes(pathSegments, pathHasAnimator, rigHashes);
        }

        if (rigHashes.Count == 0)
        {
            return;
        }

        var overlap = clipBindings.Count(rigHashes.Contains);
        if (SemanticGraphService.IsStrongAnimationAvatarMatch(clipBindings.Count, overlap))
        {
            scoredRenderers.Add((smrMeshId, overlap, sameFile));
        }
    }

    private static void CollectTransformPathHashes(
        List<string> pathSegments,
        List<bool> pathHasAnimator,
        HashSet<uint> rigHashes)
    {
        bool emittedAnimatorRelative = false;
        for (int a = 1; a < pathHasAnimator.Count; a++)
        {
            if (!pathHasAnimator[a])
            {
                continue;
            }

            emittedAnimatorRelative = true;
            var sb = new StringBuilder(128);
            for (int s = a - 1; s >= 0; s--)
            {
                var seg = pathSegments[s];
                if (string.IsNullOrEmpty(seg))
                {
                    break;
                }

                if (sb.Length > 0) sb.Append('/');
                sb.Append(seg);
                var h = SemanticGraphService.ComputeUnityBonePathHash(sb.ToString());
                if (h != 0) rigHashes.Add(h);
            }
        }

        if (emittedAnimatorRelative)
        {
            return;
        }

        pathSegments.Reverse();
        var nonEmpty = pathSegments.Where(s => !string.IsNullOrEmpty(s)).ToList();
        if (nonEmpty.Count == 0)
        {
            return;
        }

        for (int strip = 0; strip < Math.Min(3, nonEmpty.Count); strip++)
        {
            var candidatePath = string.Join("/", nonEmpty.Skip(strip));
            var fh = SemanticGraphService.ComputeUnityBonePathHash(candidatePath);
            if (fh != 0) rigHashes.Add(fh);
        }

        var leafHash = SemanticGraphService.ComputeUnityBonePathHash(nonEmpty[^1]);
        if (leafHash != 0) rigHashes.Add(leafHash);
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

    public static PreviewCandidateItem? SelectBestAnimationClipCandidate(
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
                (preferredAvatar == null || MeshPreviewGeometryHelpers.AreSamePreviewObject(candidate.Avatar, preferredAvatar))
                && (preferredMesh == null || MeshPreviewGeometryHelpers.AreSamePreviewObject(candidate.Mesh, preferredMesh))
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

    public PreviewCandidateItem? ResolveAnimationClipPreviewCandidate(PreviewCandidateItem? candidate, bool cacheRelation = true)
    {
        if (candidate == null)
        {
            return null;
        }

        var avatar = candidate.Avatar;
        var mesh = candidate.Mesh;
        if (avatar == null && !string.IsNullOrWhiteSpace(candidate.AvatarId))
        {
            avatar = _services.Coordinator.ResolveAvatarPreviewCandidate(candidate.AvatarId);
        }

        if (mesh == null && !string.IsNullOrWhiteSpace(candidate.MeshId))
        {
            mesh = _services.Coordinator.ResolveMeshPreviewCandidate(candidate.MeshId);
        }

        if (mesh == null && avatar != null)
        {
            mesh = _services.RigAndAvatar.ResolveFirstMeshForAvatar(avatar);
        }

        if (cacheRelation && avatar != null && mesh != null)
        {
            _services.RigAndAvatar.CacheAvatarMeshRelation(avatar, mesh);
        }

        return new PreviewCandidateItem
        {
            AnimationClip = candidate.AnimationClip,
            Avatar = avatar,
            Mesh = mesh,
            AvatarId = !string.IsNullOrWhiteSpace(candidate.AvatarId) ? candidate.AvatarId : MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatar),
            MeshId = !string.IsNullOrWhiteSpace(candidate.MeshId) ? candidate.MeshId : MeshPreviewGeometryHelpers.GetPreviewObjectKey(mesh),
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

    public void QueueAnimationClipPreviewCandidateBuild(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        PreviewCandidateItem? selectedCandidate = null)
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

    public List<Avatar> FindCandidateAvatarsForAnimationClip(AnimationClip clip)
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
        lock (Host.PreviewCacheLock)
        {
            if (Host.AnimationClipAvatarCache != null)
            {
                Host.AnimationClipAvatarCache.TryGetValue(clip, out cachedAvatar);
            }
        }

        AddCandidate(cachedAvatar);
        return avatars;
    }

    private List<Avatar> TryLoadAvatarsForAnimationClipFromSemanticCache(AnimationClip clip)
    {
        var avatars = new List<Avatar>();
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || clip.assetsFile == null || scanResult == null)
        {
            return avatars;
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return avatars;
        }

        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(scanResult);
        var avatarIds = Host.SqliteCache.LoadAnimationClipAvatarAssetIds(folderPath, signature, clipAssetId);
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
                Host.AnimationClipAvatarCache ??= new WeakPreviewObjectCache<AnimationClip, Avatar>();
                Host.AnimationClipAvatarCache[clip] = avatars[0];
            }
        }

        return avatars;
    }

    public List<Mesh> TryLoadMeshesForAnimationClipFromSemanticCache(AnimationClip clip)
    {
        var meshes = new List<Mesh>();
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || clip.assetsFile == null || scanResult == null)
        {
            return meshes;
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (!Host.CanUseLazySemanticRelationCache(folderPath))
        {
            return meshes;
        }

        var clipAssetId = AssetHandle.BuildUniqueID(clip.assetsFile, clip.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(scanResult);
        var meshIds = Host.SqliteCache.LoadAnimationClipMeshAssetIds(folderPath, signature, clipAssetId);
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

    public static bool IsHumanoidMuscleClip(AnimationClip? clip)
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

    public HashSet<uint> GetCachedOrExtractTransformBindingPaths(AnimationClip clip)
    {
        HashSet<uint>? bindingPaths;
        lock (Host.PreviewCacheLock)
        {
            Host.AnimationClipTransformBindingsCache ??= new WeakPreviewValueCache<AnimationClip, HashSet<uint>>();
            Host.AnimationClipTransformBindingsCache.TryGetValue(clip, out bindingPaths);
        }

        if (bindingPaths == null)
        {
            bindingPaths = SemanticGraphService.GetTransformBindingPathsBackground(clip);
            lock (Host.PreviewCacheLock)
            {
                Host.AnimationClipTransformBindingsCache ??= new WeakPreviewValueCache<AnimationClip, HashSet<uint>>();
                Host.AnimationClipTransformBindingsCache[clip] = bindingPaths;
            }
        }

        return bindingPaths;
    }

    public bool IsAnimationClipCompatibleWithMesh(AnimationClip clip, Mesh? mesh)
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
                if (SemanticGraphService.IsStrongAnimationAvatarMatch(bindingPaths.Count, overlap))
                {
                    return true;
                }
            }
        }

        // Fallback for Generic rigs where Mesh.m_BoneNameHashes is empty or all zeros:
        // compute CRC32 hashes of Animator-relative Transform paths from the owning SkinnedMeshRenderer.
        if (mesh.assetsFile != null)
        {
            _services.ModelGroup.EnsureLocalHierarchyObjectsLoadedForMesh(mesh);
            var renderer = _services.RigAndAvatar.FindSkinnedRendererForAvatarMesh(null, mesh);
            if (renderer != null && renderer.assetsFile != null)
            {
                var animatorRoots = MeshPreviewRigAndAvatarService.CollectAncestorAndFileAnimatorRoots(renderer.assetsFile, renderer);
                var transformHashes = MeshPreviewSkeletonBuilder.ComputeRendererTransformBoneHashes(
                    renderer.assetsFile,
                    renderer,
                    animatorRoots);
                if (transformHashes.Count > 0)
                {
                    var overlap = bindingPaths.Count(transformHashes.Contains);
                    return SemanticGraphService.IsStrongAnimationAvatarMatch(bindingPaths.Count, overlap);
                }
            }
        }

        return false;
    }

    public bool IsAnimationClipCompatibleWithAvatar(AnimationClip clip, Avatar avatar)
    {
        lock (Host.PreviewCacheLock)
        {
            if (Host.AnimationClipAvatarCache != null
                && Host.AnimationClipAvatarCache.TryGetValue(clip, out var cachedAvatar)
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
            ? SemanticGraphService.ExtractAvatarRigBoneHashes(avatar)
            : SemanticGraphService.ExtractAvatarBindingPathHashes(avatar);
        if (avatarPathHashes.Count == 0)
        {
            return false;
        }

        var overlap = bindingPaths.Count(avatarPathHashes.Contains);
        return SemanticGraphService.IsStrongAnimationAvatarMatch(bindingPaths.Count, overlap);
    }
}
