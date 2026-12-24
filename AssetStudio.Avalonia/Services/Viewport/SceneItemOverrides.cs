#nullable enable
using System;

namespace AssetStudio.Avalonia.Services.Viewport;

internal static class SceneItemOverrides
{
    internal static bool MatchesSceneItemTransformOverride(
        Scene3DRenderItem? item,
        Scene3DLiveTransformOverride? transformOverride)
    {
        if (item == null || transformOverride == null || transformOverride.GameObjectPathId == 0)
        {
            return false;
        }

        if (item.GameObjectPathId != transformOverride.GameObjectPathId)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(transformOverride.SourceFileName)
            || string.IsNullOrWhiteSpace(item.SourceFileName))
        {
            return true;
        }

        return GetFileNameCrossPlatformSpan(item.SourceFileName).Equals(
            GetFileNameCrossPlatformSpan(transformOverride.SourceFileName),
            StringComparison.OrdinalIgnoreCase);
    }

    internal static void ComputeEffectiveWorldBounds(
        Scene3DRenderItem item,
        Scene3DPreviewSnapshot? snapshot,
        Scene3DLiveTransformOverride? transformOverride,
        out System.Numerics.Matrix4x4 effectiveWorldMatrix,
        out System.Numerics.Vector3 effectiveWorldMin,
        out System.Numerics.Vector3 effectiveWorldMax,
        out bool effectiveIsActive)
    {
        if (!MatchesSceneItemTransformOverride(item, transformOverride))
        {
            effectiveWorldMatrix = item.WorldMatrix;
            effectiveWorldMin = item.WorldMin;
            effectiveWorldMax = item.WorldMax;
            effectiveIsActive = item.IsActive;
            return;
        }

        effectiveWorldMatrix = transformOverride!.WorldMatrix;
        effectiveIsActive = transformOverride.IsActive;

        if (snapshot != null
            && (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
            && (snapshot.UniqueMeshes[item.MeshIndex].LocalMax - snapshot.UniqueMeshes[item.MeshIndex].LocalMin).LengthSquared() > 1e-10f)
        {
            var uMesh = snapshot.UniqueMeshes[item.MeshIndex];
            Scene3DSceneBuilder.TransformAabb(uMesh.LocalMin, uMesh.LocalMax, effectiveWorldMatrix, out effectiveWorldMin, out effectiveWorldMax);
            return;
        }

        if (System.Numerics.Matrix4x4.Invert(item.WorldMatrix, out var invOld))
        {
            var deltaMatrix = invOld * effectiveWorldMatrix;
            Scene3DSceneBuilder.TransformAabb(item.WorldMin, item.WorldMax, deltaMatrix, out effectiveWorldMin, out effectiveWorldMax);
            return;
        }

        var translationDelta = effectiveWorldMatrix.Translation - item.WorldMatrix.Translation;
        effectiveWorldMin = item.WorldMin + translationDelta;
        effectiveWorldMax = item.WorldMax + translationDelta;
    }

    internal static bool PassesFilterWithOverride(Scene3DRenderItem item, Scene3DFilterOptions filters, bool effectiveIsActive)
    {
        if (item.IsShadowsOnly) return false;
        if (!effectiveIsActive && !filters.ShowInactiveObjects) return false;
        if (item.IsCollider)
        {
            if (!filters.ShowColliders) return false;
            if (item.IsTrigger && !filters.ShowTriggers) return false;
        }
        else if (!filters.ShowRenderers)
        {
            return false;
        }

        if (filters.VisibleLayers != null && !filters.VisibleLayers.Contains(item.Layer))
        {
            return false;
        }

        return true;
    }

    internal static string GetFileNameCrossPlatform(string path)
    {
        var span = GetFileNameCrossPlatformSpan(path);
        return span.Length == path.Length ? path : span.ToString();
    }

    private static ReadOnlySpan<char> GetFileNameCrossPlatformSpan(string path)
    {
        var trimmed = path.AsSpan().Trim();
        int lastSlash = trimmed.LastIndexOfAny('/', '\\');
        return lastSlash >= 0 ? trimmed.Slice(lastSlash + 1) : trimmed;
    }

    internal static Scene3DLiveTransformOverride? FindTransformOverrideForItem(
        Scene3DRenderItem item,
        Scene3DLiveTransformOverride[] overrides)
    {
        for (int i = 0; i < overrides.Length; i++)
        {
            if (MatchesSceneItemTransformOverride(item, overrides[i]))
            {
                return overrides[i];
            }
        }

        return null;
    }
}
