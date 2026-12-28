#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Vector3 = System.Numerics.Vector3;

internal readonly record struct SceneStreamingKeepSets(
    HashSet<int> KeepMeshKeys,
    HashSet<int> KeepTextureKeys,
    HashSet<string> ProtectedBundlePaths)
{
    public static SceneStreamingKeepSets Compute(
        Scene3DPreviewSnapshot snapshot,
        ReadOnlySpan<Scene3DRenderItem> draws,
        IReadOnlySet<int>? selectedItemIndices,
        WalkCollisionEnvelope walkEnvelope,
        Func<string, string?>? resolveDiskPathByFileName = null)
    {
        var keepMeshes = new HashSet<int>();
        var keepTextures = new HashSet<int>();
        var protectedBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = snapshot.Items;
        var uniqueMeshes = snapshot.UniqueMeshes;

        for (int i = 0; i < draws.Length; i++)
        {
            if (draws[i] is { } drawn) Protect(drawn, false);
        }
        if (selectedItemIndices != null)
        {
            foreach (int index in selectedItemIndices)
            {
                if ((uint)index < (uint)items.Count && items[index] is { } selected && selected.Index == index)
                {
                    Protect(selected, false);
                    continue;
                }
                var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
                if (accelerator.TryGetSlotByLogicalItemIndex(index, out int slot))
                    Protect(items[accelerator.OriginalItemIndices[slot]], false);
            }
        }

        if (walkEnvelope.IsActive)
        {
            var terrainColliders = snapshot.TerrainColliders;
            for (int i = 0; i < terrainColliders.Count; i++)
            {
                var tc = terrainColliders[i];
                if (!tc.IsActive || !tc.IsEnabled)
                {
                    continue;
                }
                if (AabbIntersects(tc.WorldMin, tc.WorldMax, walkEnvelope.BoundsMin, walkEnvelope.BoundsMax))
                {
                    AddProtectedBundle(protectedBundles, tc.TerrainDataOriginalPath, tc.TerrainDataSourceFileName, resolveDiskPathByFileName);
                }
            }

            var spatial = Scene3DCullingAccelerator.GetOrCreate(snapshot).GetOrBuildSpatialIndex();
            var candidates = new List<int>();
            spatial.QueryBox(walkEnvelope.BoundsMin, walkEnvelope.BoundsMax, candidates);
            ProtectWalkResources(candidates);
            candidates.Clear();
            spatial.QuerySweptEnvelope(walkEnvelope.Origin, walkEnvelope.Velocity, walkEnvelope.LookAheadSeconds,
                walkEnvelope.CoreRadius, walkEnvelope.CoreRadius, candidates);
            ProtectWalkResources(candidates);
        }

        return new SceneStreamingKeepSets(keepMeshes, keepTextures, protectedBundles);

        void ProtectWalkResources(List<int> candidates)
        {
            foreach (int index in candidates)
            {
                if ((uint)index < (uint)items.Count && items[index] is { } item)
                {
                    Protect(item, item.IsCollider || !string.IsNullOrEmpty(item.TerrainDataId));
                }
            }
        }

        void Protect(Scene3DRenderItem item, bool isWalkProtected)
        {
            if (item.MeshIndex >= 0)
            {
                keepMeshes.Add(item.MeshIndex);
                if (isWalkProtected && (uint)item.MeshIndex < (uint)uniqueMeshes.Count)
                {
                    var um = uniqueMeshes[item.MeshIndex];
                    AddProtectedBundle(protectedBundles, um.MeshOriginalPath, um.MeshSourceFileName, resolveDiskPathByFileName);
                }
            }

            if (item.TextureIndex >= 0) keepTextures.Add(item.TextureIndex);
            if (item.NormalTextureIndex >= 0) keepTextures.Add(item.NormalTextureIndex);
            if (item.MaskTextureIndex >= 0) keepTextures.Add(item.MaskTextureIndex);
            if (item.EmissionTextureIndex >= 0) keepTextures.Add(item.EmissionTextureIndex);
            if (item.DetailAlbedoTextureIndex >= 0) keepTextures.Add(item.DetailAlbedoTextureIndex);
            if (item.DetailNormalTextureIndex >= 0) keepTextures.Add(item.DetailNormalTextureIndex);
            if (item.HeightTextureIndex >= 0) keepTextures.Add(item.HeightTextureIndex);
            if (item.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps)
                {
                    if (map.TextureIndex >= 0)
                    {
                        keepTextures.Add(map.TextureIndex);
                    }
                }
            }

            if (isWalkProtected && !string.IsNullOrWhiteSpace(item.SourceFileName))
            {
                AddProtectedBundle(protectedBundles, null, item.SourceFileName, resolveDiskPathByFileName);
            }
        }
    }

    private static bool AabbIntersects(in Vector3 minA, in Vector3 maxA, in Vector3 minB, in Vector3 maxB) =>
        minA.X <= maxB.X && maxA.X >= minB.X
        && minA.Y <= maxB.Y && maxA.Y >= minB.Y
        && minA.Z <= maxB.Z && maxA.Z >= minB.Z;

    private static void AddProtectedBundle(
        HashSet<string> target,
        string? originalPath,
        string? sourceFileName,
        Func<string, string?>? resolveDiskPathByFileName)
    {
        if (!string.IsNullOrWhiteSpace(originalPath))
        {
            target.Add(originalPath);
            return;
        }

        if (!string.IsNullOrWhiteSpace(sourceFileName) && resolveDiskPathByFileName != null)
        {
            var resolved = resolveDiskPathByFileName(sourceFileName);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                target.Add(resolved);
            }
        }
    }
}
