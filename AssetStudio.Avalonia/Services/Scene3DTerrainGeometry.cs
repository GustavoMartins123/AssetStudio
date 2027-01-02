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

    internal static Scene3DMeshGeometryPayload Build(TerrainData data, TerrainPatch patch) =>
        Build(data, patch, neighbors: null, lodSpec: default);

    internal static Scene3DMeshGeometryPayload Build(
        TerrainData data,
        TerrainPatch patch,
        TerrainNeighborHeightmaps? neighbors,
        TerrainPatchLodSpec lodSpec = default)
    {
        var options = lodSpec.EnableLod
            ? new TerrainConversionOptions { MaxGridResolution = Math.Max(patch.Width, patch.Height), CompositeSplatmap = false }
            : GeometryOptions;
        var mesh = TerrainMeshConverter.BuildTerrainMeshData(
            data,
            options,
            textureResolver: null,
            layerResolver: null,
            patch: patch,
            neighbors: neighbors,
            lodSpec: lodSpec)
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

    internal static TerrainPatchLodSpec SelectPatchLod(
        TerrainData data,
        TerrainPatch patch,
        in Matrix world,
        Vec3 cameraWorldPos,
        float viewportHeightPixels,
        float verticalFovRadians,
        float heightmapPixelError,
        int minLodSimplification,
        int maxLod,
        bool enableLod,
        int leftNeighborLod = -1,
        int rightNeighborLod = -1,
        int bottomNeighborLod = -1,
        int topNeighborLod = -1,
        bool addTransitionSkirts = false,
        float skirtDepth = 0f)
    {
        if (!enableLod || data == null || !data.HasValidHeightmap)
        {
            return default;
        }

        var hm = data.m_Heightmap;
        int minCells = Math.Max(1, Math.Min(patch.Width - 1, patch.Height - 1));
        int availableLevels = 0;
        for (int s = minCells; s >= 2; s >>= 1)
        {
            availableLevels++;
        }
        if (availableLevels <= 0)
        {
            return new TerrainPatchLodSpec(0, leftNeighborLod, rightNeighborLod, bottomNeighborLod, topNeighborLod, EnableLod: true);
        }

        // Unity HeightmapMaximumLOD skips LODs 0..N-1 when LOD is enabled (0 allows full LOD0).
        int effectiveMax = availableLevels;
        int minLodFloor = Math.Max(maxLod, minLodSimplification);
        int effectiveMin = Math.Clamp(minLodFloor, 0, effectiveMax);

        float unit = TerrainMeshConverter.HeightUnit(hm);
        int srcW = hm.EffectiveWidth;
        var heights = hm.m_Heights;
        float xMid = (patch.X + (patch.Width - 1) * 0.5f) * hm.m_Scale.X;
        float zMid = (patch.Z + (patch.Height - 1) * 0.5f) * hm.m_Scale.Z;
        var localCenter = new Vec3(-xMid, hm.m_Scale.Y * 0.5f, zMid);
        var worldCenter = Vec3.Transform(localCenter, world);
        float radius = new Vec3((patch.Width - 1) * hm.m_Scale.X * 0.5f, hm.m_Scale.Y * 0.5f, (patch.Height - 1) * hm.m_Scale.Z * 0.5f).Length();
        float dist = MathF.Max(1e-3f, Vec3.Distance(cameraWorldPos, worldCenter) - radius);

        float safeHeight = float.IsFinite(viewportHeightPixels) && viewportHeightPixels > 1f ? viewportHeightPixels : 1080f;
        float safeFov = float.IsFinite(verticalFovRadians) && verticalFovRadians > 0.01f && verticalFovRadians < MathF.PI - 0.01f
            ? verticalFovRadians
            : MathF.PI / 3f;
        float projScale = safeHeight / (2f * MathF.Tan(safeFov * 0.5f));
        float targetPixelError = float.IsFinite(heightmapPixelError) && heightmapPixelError > 0f ? heightmapPixelError : 5f;

        int chosen = effectiveMin;
        for (int level = effectiveMin + 1; level <= effectiveMax; level++)
        {
            int step = 1 << level;
            float maxErr = 0f;
            for (int lz = 0; lz < patch.Height; lz++)
            {
                int z0 = (lz / step) * step;
                int z1 = Math.Min(patch.Height - 1, z0 + step);
                float tz = z1 > z0 ? (lz - z0) / (float)(z1 - z0) : 0f;
                int gz = patch.Z + lz;
                int gz0 = patch.Z + z0;
                int gz1 = patch.Z + z1;
                for (int lx = 0; lx < patch.Width; lx++)
                {
                    int x0 = (lx / step) * step;
                    int x1 = Math.Min(patch.Width - 1, x0 + step);
                    float tx = x1 > x0 ? (lx - x0) / (float)(x1 - x0) : 0f;
                    int gx = patch.X + lx;
                    int gx0 = patch.X + x0;
                    int gx1 = patch.X + x1;

                    float actual = Math.Max((short)0, heights[gz * srcW + gx]) * unit;
                    float h00 = Math.Max((short)0, heights[gz0 * srcW + gx0]) * unit;
                    float h10 = Math.Max((short)0, heights[gz0 * srcW + gx1]) * unit;
                    float h01 = Math.Max((short)0, heights[gz1 * srcW + gx0]) * unit;
                    float h11 = Math.Max((short)0, heights[gz1 * srcW + gx1]) * unit;
                    float approx = tx <= tz
                        ? h00 + tz * (h01 - h00) + tx * (h11 - h01)
                        : h00 + tx * (h10 - h00) + tz * (h11 - h10);
                    float err = MathF.Abs(actual - approx);
                    if (err > maxErr) maxErr = err;
                }
            }

            if ((maxErr * projScale) / dist <= targetPixelError)
            {
                chosen = level;
            }
            else
            {
                break;
            }
        }

        return new TerrainPatchLodSpec(
            LodLevel: chosen,
            LeftNeighborLod: leftNeighborLod,
            RightNeighborLod: rightNeighborLod,
            BottomNeighborLod: bottomNeighborLod,
            TopNeighborLod: topNeighborLod,
            EnableLod: true,
            AddTransitionSkirts: addTransitionSkirts,
            SkirtDepth: skirtDepth);
    }

    internal static Scene3DMeshGeometryPayload[] BuildPatchLodChain(
        TerrainData data,
        TerrainPatch patch,
        TerrainNeighborHeightmaps? neighbors,
        bool enableLod,
        int maxLodLevels = -1)
    {
        if (!enableLod)
        {
            return [Build(data, patch, neighbors, default)];
        }

        int minCells = Math.Max(1, Math.Min(patch.Width - 1, patch.Height - 1));
        int levels = 0;
        for (int s = minCells; s >= 2; s >>= 1)
        {
            levels++;
        }
        if (maxLodLevels >= 0)
        {
            levels = Math.Min(levels, maxLodLevels);
        }

        var chain = new Scene3DMeshGeometryPayload[levels + 1];
        for (int lod = 0; lod <= levels; lod++)
        {
            chain[lod] = Build(data, patch, neighbors, new TerrainPatchLodSpec(LodLevel: lod, EnableLod: true));
        }
        return chain;
    }

    internal int Append(Scene3DTerrainPlacement tile, TerrainData data, Scene3DResolvedSurface? surface,
        bool retainSource, List<Scene3DUniqueMesh> meshes, List<Scene3DRenderItem> items, List<Scene3DTextureRef> textures,
        Func<string, bool, Texture2D?, bool, int> internTexture, ref Vec3 sceneMin, ref Vec3 sceneMax,
        ref bool hasBounds, CancellationToken token) =>
        Append(tile, data, surface, retainSource, meshes, items, textures, internTexture, ref sceneMin, ref sceneMax,
            ref hasBounds, token, neighbors: null, lodSpec: default);

    internal int Append(Scene3DTerrainPlacement tile, TerrainData data, Scene3DResolvedSurface? surface,
        bool retainSource, List<Scene3DUniqueMesh> meshes, List<Scene3DRenderItem> items, List<Scene3DTextureRef> textures,
        Func<string, bool, Texture2D?, bool, int> internTexture, ref Vec3 sceneMin, ref Vec3 sceneMax,
        ref bool hasBounds, CancellationToken token,
        TerrainNeighborHeightmaps? neighbors,
        TerrainPatchLodSpec lodSpec = default)
    {
        if (!data.HasValidHeightmap || data.IsTruncated)
            throw new InvalidDataException($"TerrainData '{data.m_Name}' ({tile.Data.FileName}#{tile.Data.PathId}) has an unreadable heightmap.");
        int initialMeshCount = meshes.Count;
        int initialItemCount = items.Count;
        var initialSceneMin = sceneMin;
        var initialSceneMax = sceneMax;
        bool initialHasBounds = hasBounds;
        bool usePreparedWithNeighborsOrLod = neighbors != null || lodSpec.EnableLod;
        bool addedNewPatches = false;
        try
        {
            (int Start, int End) range;
            if (usePreparedWithNeighborsOrLod)
            {
                int start = meshes.Count;
                AddPatches(meshes, data, retainSource, token, neighbors, lodSpec);
                range = (start, meshes.Count);
                addedNewPatches = range.End > range.Start;
            }
            else if (!_patches.TryGetValue(tile.Data, out range))
            {
                int start = meshes.Count;
                AddPatches(meshes, data, retainSource, token, neighbors: null, lodSpec: default);
                range = (start, meshes.Count);
                addedNewPatches = range.End > range.Start;
            }
            if (range.Start == range.End) return 0;
            var first = meshes[range.Start];
            var splats = data.m_SplatDatabase;
            bool painted = splats.m_TerrainLayers.Any(layer => !layer.IsNull)
                || (splats.m_TerrainLayers.Count == 0 && splats.m_Splats.Any(splat => splat?.texture is { IsNull: false }));
            int albedo = -1, normal = -1, mask = -1, emission = -1;
            if (painted)
            {
                albedo = internTexture(first.TerrainDataId, false, null, false);
            }
            else if (surface != null)
            {
                albedo = internTexture(surface.TextureAssetId, surface.PreserveAlpha, surface.DirectTexture, false);
                normal = internTexture(surface.NormalTextureAssetId, true, surface.DirectNormalTexture, true);
                mask = internTexture(surface.MaskTextureAssetId, true, surface.DirectMaskTexture, false);
                emission = internTexture(surface.EmissionTextureAssetId, false, surface.DirectEmissionTexture, false);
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
            if (painted && albedo >= 0)
            {
                textures[albedo] = textures[albedo] with { TerrainMeshIndex = range.Start };
            }
            if (!usePreparedWithNeighborsOrLod && addedNewPatches)
            {
                _patches.Add(tile.Data, range);
            }
            return range.End - range.Start;
        }
        catch
        {
            if (items.Count > initialItemCount)
            {
                items.RemoveRange(initialItemCount, items.Count - initialItemCount);
            }
            if (meshes.Count > initialMeshCount)
            {
                meshes.RemoveRange(initialMeshCount, meshes.Count - initialMeshCount);
            }
            sceneMin = initialSceneMin;
            sceneMax = initialSceneMax;
            hasBounds = initialHasBounds;
            throw;
        }
    }

    private static void AddPatches(
        List<Scene3DUniqueMesh> meshes,
        TerrainData data,
        bool retainSource,
        CancellationToken token,
        TerrainNeighborHeightmaps? neighbors,
        TerrainPatchLodSpec lodSpec)
    {
        var map = data.m_Heightmap;
        int cellsX = map.EffectiveWidth - 1, cellsZ = map.EffectiveHeight - 1;
        if (map.m_Holes.Length != 0 && map.m_Holes.Length != (long)cellsX * cellsZ)
            throw new InvalidDataException($"TerrainData '{data.m_Name}' has an unsupported hole mask length ({map.m_Holes.Length}).");
        float unit = TerrainMeshConverter.HeightUnit(map);
        bool prebuildGeometry = neighbors != null || lodSpec.EnableLod;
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
            var patch = new TerrainPatch(x, z, endX - x + 1, endZ - z + 1);
            Scene3DMeshGeometryPayload? prepared = null;
            if (prebuildGeometry)
            {
                var patchLod = lodSpec.EnableLod
                    ? lodSpec with
                    {
                        LeftNeighborLod = x == 0 ? lodSpec.LeftNeighborLod : lodSpec.LodLevel,
                        RightNeighborLod = endX == cellsX ? lodSpec.RightNeighborLod : lodSpec.LodLevel,
                        BottomNeighborLod = z == 0 ? lodSpec.BottomNeighborLod : lodSpec.LodLevel,
                        TopNeighborLod = endZ == cellsZ ? lodSpec.TopNeighborLod : lodSpec.LodLevel
                    }
                    : default;
                prepared = Build(data, patch, neighbors, patchLod);
                if (!prepared.IsValid) continue;
            }
            float y0 = Math.Max((short)0, min) * unit, y1 = max * unit;
            meshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = meshes.Count, Name = data.m_Name, MeshSourceFileName = data.assetsFile.fileName,
                MeshOriginalPath = data.assetsFile.originalPath, MeshPathId = data.m_PathID,
                TerrainPatch = patch, SourceTerrain = retainSource ? data : null,
                PreparedGeometry = prepared,
                LocalMin = new(-endX * map.m_Scale.X, Math.Min(y0, y1), z * map.m_Scale.Z),
                LocalMax = new(-x * map.m_Scale.X, Math.Max(y0, y1), endZ * map.m_Scale.Z)
            });
        }
    }
}
