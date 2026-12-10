using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetRef = AssetStudio.Avalonia.Services.Scene3DStreamingSceneAssembler.AssetRefKey;
using Matrix = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed record Scene3DTerrainPlacement(AssetRef Data, AssetRef Material, string Name, string Path,
    string SourceFile, long GameObjectId, int Layer, bool Active, Matrix World, byte Shadows, byte ProbeUsage,
    int Lightmap, Vec4 LightmapST, int DynamicLightmap, Vec4 DynamicLightmapST)
{
    internal static Scene3DTerrainPlacement Read(Terrain terrain, GameObject go, string path, bool active,
        Matrix world, AssetsManager manager)
    {
        var data = terrain.m_TerrainData;
        var material = terrain.m_MaterialTemplate;
        return new(
            Scene3DStreamingSceneAssembler.ResolvePPtrRef(terrain.assetsFile, data.m_FileID, data.m_PathID, manager, ClassIDType.TerrainData),
            Scene3DStreamingSceneAssembler.ResolvePPtrRef(terrain.assetsFile, material.m_FileID, material.m_PathID, manager, ClassIDType.Material),
            go.m_Name, path, go.assetsFile.fileName, go.m_PathID, Math.Clamp(go.m_Layer, 0, 31), active && terrain.Enabled,
            world, (byte)terrain.m_ShadowCastingMode, (byte)terrain.m_ReflectionProbeUsage,
            terrain.m_LightmapIndex >= 0xfffe ? -1 : terrain.m_LightmapIndex,
            Scene3DSceneBuilder.SanitizeLightmapScaleOffset(terrain.m_LightmapTilingOffset),
            terrain.m_LightmapIndexDynamic >= 0xfffe ? -1 : terrain.m_LightmapIndexDynamic,
            Scene3DSceneBuilder.SanitizeLightmapScaleOffset(terrain.m_LightmapTilingOffsetDynamic));
    }
}

internal sealed class Scene3DTerrainGeometry
{
    private const int PatchCells = 256;
    private static readonly TerrainConversionOptions GeometryOptions = new() { MaxGridResolution = PatchCells + 1, CompositeSplatmap = false };
    private readonly Dictionary<AssetRef, (int Start, int End)> _patches = new();

    internal static Scene3DMeshGeometryPayload Build(TerrainData data, TerrainPatch patch)
    {
        var mesh = TerrainMeshConverter.BuildTerrainMeshData(data, GeometryOptions, patch: patch)
            ?? throw new InvalidDataException($"TerrainData '{data.m_Name}' has no readable heightmap.");
        if (mesh.Indices.Length == 0) return Scene3DMeshGeometryPayload.Empty;
        var vertices = new float[mesh.Positions.Length * Scene3DMeshGeometryPayload.VertexFloatStride];
        var uv1 = new float[mesh.Positions.Length * 2];
        for (int i = 0; i < mesh.Positions.Length; i++)
        {
            int o = i * Scene3DMeshGeometryPayload.VertexFloatStride;
            var p = mesh.Positions[i];
            var n = mesh.Normals[i];
            vertices[o] = -p.X;
            vertices[o + 1] = p.Y;
            vertices[o + 2] = p.Z;
            vertices[o + 3] = -n.X;
            vertices[o + 4] = n.Y;
            vertices[o + 5] = n.Z;
            vertices[o + 6] = uv1[2 * i] = mesh.UVs[i].X;
            vertices[o + 7] = uv1[2 * i + 1] = mesh.UVs[i].Y;
        }
        var indices = mesh.Indices;
        for (int i = 0; i < indices.Length; i += 3)
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
        return new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv = vertices, Indices = indices, Uv1 = uv1,
            OccluderMesh = Scene3DOccluderMesh.FromInterleavedPosNormUv(vertices, indices)
        };
    }

    internal int Append(Scene3DTerrainPlacement tile, TerrainData data, Scene3DResolvedSurface? surface,
        bool retainSource, List<Scene3DUniqueMesh> meshes, List<Scene3DRenderItem> items, List<Scene3DTextureRef> textures,
        Func<string, bool, Texture2D?, bool, bool, int> internTexture, ref Vec3 sceneMin, ref Vec3 sceneMax,
        ref bool hasBounds, CancellationToken token)
    {
        if (!data.HasValidHeightmap || data.IsTruncated)
            throw new InvalidDataException($"TerrainData '{data.m_Name}' ({tile.Data.FileName}#{tile.Data.PathId}) has an unreadable heightmap.");
        if (!_patches.TryGetValue(tile.Data, out var range))
        {
            int start = meshes.Count;
            AddPatches(meshes, data, retainSource, token);
            range = (start, meshes.Count);
            _patches.Add(tile.Data, range);
        }
        if (range.Start == range.End) return 0;
        var first = meshes[range.Start];
        var splats = data.m_SplatDatabase;
        bool painted = splats.m_TerrainLayers.Any(layer => !layer.IsNull)
            || (splats.m_TerrainLayers.Count == 0 && splats.m_Splats.Any(splat => splat?.texture is { IsNull: false }));
        int albedo = -1, normal = -1, mask = -1, emission = -1;
        if (painted)
        {
            albedo = internTexture(first.TerrainDataId, false, null, false, false);
            textures[albedo] = textures[albedo] with { TerrainMeshIndex = range.Start };
        }
        else if (surface != null)
        {
            albedo = internTexture(surface.TextureAssetId, surface.PreserveAlpha, surface.DirectTexture, false, false);
            normal = internTexture(surface.NormalTextureAssetId, true, surface.DirectNormalTexture, true, true);
            mask = internTexture(surface.MaskTextureAssetId, true, surface.DirectMaskTexture, true, false);
            emission = internTexture(surface.EmissionTextureAssetId, false, surface.DirectEmissionTexture, true, false);
        }
        for (int i = range.Start; i < range.End; i++)
        {
            var mesh = meshes[i];
            Scene3DSceneBuilder.TransformAabb(mesh.LocalMin, mesh.LocalMax, tile.World, out var min, out var max);
            items.Add(new Scene3DRenderItem
            {
                Index = items.Count, MeshIndex = i, MeshSourceFileName = mesh.MeshSourceFileName, MeshPathId = mesh.MeshPathId,
                TerrainDataId = mesh.TerrainDataId, Name = tile.Name, HierarchyPath = tile.Path, SourceFileName = tile.SourceFile,
                GameObjectPathId = tile.GameObjectId, Layer = tile.Layer, LayerName = Scene3DSceneBuilder.GetUnityLayerName(tile.Layer),
                IsActive = tile.Active, WorldMatrix = tile.World, WorldMin = min, WorldMax = max, CastShadows = tile.Shadows,
                ReflectionProbeUsage = tile.ProbeUsage, LightmapIndex = tile.Lightmap, LightmapScaleOffset = tile.LightmapST,
                DynamicLightmapIndex = tile.DynamicLightmap, DynamicLightmapScaleOffset = tile.DynamicLightmapST,
                MaterialPathId = tile.Material.PathId, MaterialSourceFileName = tile.Material.FileName ?? string.Empty,
                MaterialAssetId = surface?.MaterialAssetId ?? string.Empty, MaterialName = surface?.MaterialName ?? string.Empty,
                ShaderName = surface?.ShaderName ?? string.Empty, TextureIndex = albedo, NormalTextureIndex = normal,
                MaskTextureIndex = mask, EmissionTextureIndex = emission, MaskPackingKind = surface?.MaskPackingKind ?? 0,
                NormalScale = surface?.NormalScale ?? 1, Metallic = surface?.Metallic ?? 0, Roughness = surface?.Roughness ?? 1,
                EmissionColor = surface?.EmissionColor ?? Vec3.Zero, IsUnlit = surface?.IsUnlit == true, IsToon = surface?.IsToon == true,
                ShadingMode = surface?.ShadingMode ?? Scene3DShadingMode.PbrApproximation,
                Tint = painted ? Vec4.One : surface?.BaseColor ?? Vec4.One,
                UvScaleOffset = painted ? new(1, 1, 0, 0) : surface?.UvScaleOffset ?? new(1, 1, 0, 0)
            });
            Scene3DSceneBuilder.ExpandSceneBounds(min, max, ref sceneMin, ref sceneMax, ref hasBounds);
        }
        return range.End - range.Start;
    }

    private static void AddPatches(List<Scene3DUniqueMesh> meshes, TerrainData data, bool retainSource, CancellationToken token)
    {
        var map = data.m_Heightmap;
        int cellsX = map.EffectiveWidth - 1, cellsZ = map.EffectiveHeight - 1;
        if (map.m_Holes.Length != 0 && map.m_Holes.Length != (long)cellsX * cellsZ)
            throw new InvalidDataException($"TerrainData '{data.m_Name}' has an unsupported hole mask length ({map.m_Holes.Length}).");
        float unit = TerrainMeshConverter.HeightUnit(map);
        for (int z = 0; z < cellsZ; z += PatchCells)
        for (int x = 0; x < cellsX; x += PatchCells)
        {
            token.ThrowIfCancellationRequested();
            int endX = Math.Min(x + PatchCells, cellsX), endZ = Math.Min(z + PatchCells, cellsZ);
            short min = short.MaxValue, max = 0;
            bool hasSurface = map.m_Holes.Length == 0;
            for (int row = z; row <= endZ; row++)
            {
                var heights = map.m_Heights.AsSpan(row * map.EffectiveWidth + x, endX - x + 1);
                foreach (short height in heights)
                {
                    min = Math.Min(min, height);
                    max = Math.Max(max, height);
                }
                if (!hasSurface && row < endZ)
                    hasSurface = map.m_Holes.AsSpan(row * cellsX + x, endX - x).ContainsAnyExcept((byte)0);
            }
            if (!hasSurface) continue;
            float y0 = Math.Max((short)0, min) * unit, y1 = max * unit;
            meshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = meshes.Count, Name = data.m_Name, MeshSourceFileName = data.assetsFile.fileName,
                MeshOriginalPath = data.assetsFile.originalPath, MeshPathId = data.m_PathID,
                TerrainPatch = new TerrainPatch(x, z, endX - x + 1, endZ - z + 1), SourceTerrain = retainSource ? data : null,
                LocalMin = new(-endX * map.m_Scale.X, Math.Min(y0, y1), z * map.m_Scale.Z),
                LocalMax = new(-x * map.m_Scale.X, Math.Max(y0, y1), endZ * map.m_Scale.Z)
            });
        }
    }
}
