#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio;

namespace AssetStudio.Avalonia.Services;

public static class AnimationClipCandidateSelectionService
{
    public static PreviewCandidateItem? SelectBestCandidate(
        AnimationClip clip,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        Avatar? preferredAvatar = null,
        Mesh? preferredMesh = null,
        string? preferredAvatarId = null,
        string? preferredMeshId = null,
        Func<AnimationClip, Avatar, bool>? isCompatibleWithAvatar = null,
        Func<AnimationClip, Mesh, bool>? isCompatibleWithMesh = null)
    {
        if (candidates == null || candidates.Count == 0)
        {
            return null;
        }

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

        var linkedAvatarAndMesh = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && HasAvatar(c) && HasMesh(c));
        if (linkedAvatarAndMesh != null)
        {
            return linkedAvatarAndMesh;
        }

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

        var linkedMeshOnly = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && HasMesh(c));
        if (linkedMeshOnly != null)
        {
            return linkedMeshOnly;
        }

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

        var linkedAvatarOnly = candidates.FirstOrDefault(c =>
            !c.IsCurrentPreviewFallback && HasAvatar(c));
        if (linkedAvatarOnly != null)
        {
            return linkedAvatarOnly;
        }

        return candidates.FirstOrDefault(c => !c.IsCurrentPreviewFallback)
            ?? candidates.FirstOrDefault(c => c.IsCurrentPreviewFallback && IsCurrentCandidateCompatible(c));
    }

    public static string GetPreviewObjectKey(AssetStudio.Object? asset)
    {
        if (asset == null)
        {
            return string.Empty;
        }

        return asset.assetsFile != null
            ? AssetHandle.BuildUniqueID(asset.assetsFile, asset.m_PathID)
            : $"runtime:{asset.GetType().Name}:{asset.m_PathID}";
    }

    public static bool AreSamePreviewObject(AssetStudio.Object? left, AssetStudio.Object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        var leftKey = GetPreviewObjectKey(left);
        var rightKey = GetPreviewObjectKey(right);
        return !string.IsNullOrEmpty(leftKey)
            && !string.IsNullOrEmpty(rightKey)
            && string.Equals(leftKey, rightKey, StringComparison.Ordinal);
    }
}
