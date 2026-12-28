#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed record TerrainTileNode(
    int Index,
    TerrainData Data,
    Matrix4x4 WorldMatrix,
    int GroupingId,
    bool AllowAutoConnect,
    float HeightmapPixelError = 5f,
    int HeightmapMinimumLodSimplification = 0,
    int HeightmapMaximumLod = 0);

internal sealed class TerrainTileNeighbors
{
    private TerrainNeighborHeightmaps? _cachedAlignedLinks;
    private TerrainNeighborHeightmaps? _cachedUnalignedLinks;

    internal int LeftIndex { get; init; } = -1;
    internal int RightIndex { get; init; } = -1;
    internal int BottomIndex { get; init; } = -1;
    internal int TopIndex { get; init; } = -1;
    internal int BottomLeftIndex { get; set; } = -1;
    internal int BottomRightIndex { get; set; } = -1;
    internal int TopLeftIndex { get; set; } = -1;
    internal int TopRightIndex { get; set; } = -1;

    internal TerrainData? LeftData { get; init; }
    internal TerrainData? RightData { get; init; }
    internal TerrainData? BottomData { get; init; }
    internal TerrainData? TopData { get; init; }
    internal TerrainData? BottomLeftData { get; set; }
    internal TerrainData? BottomRightData { get; set; }
    internal TerrainData? TopLeftData { get; set; }
    internal TerrainData? TopRightData { get; set; }

    internal float LeftOffsetY { get; init; }
    internal float RightOffsetY { get; init; }
    internal float BottomOffsetY { get; init; }
    internal float TopOffsetY { get; init; }
    internal float BottomLeftOffsetY { get; set; }
    internal float BottomRightOffsetY { get; set; }
    internal float TopLeftOffsetY { get; set; }
    internal float TopRightOffsetY { get; set; }

    internal bool HasAnyNeighbor =>
        LeftIndex >= 0 || RightIndex >= 0 || BottomIndex >= 0 || TopIndex >= 0
        || BottomLeftIndex >= 0 || BottomRightIndex >= 0 || TopLeftIndex >= 0 || TopRightIndex >= 0;

    internal TerrainNeighborHeightmaps? ToHeightmapLinks(bool alignBoundaryHeights = true)
    {
        if (!HasAnyNeighbor)
        {
            return null;
        }

        if (alignBoundaryHeights)
        {
            return _cachedAlignedLinks ??= BuildLinks(true);
        }

        return _cachedUnalignedLinks ??= BuildLinks(false);
    }

    private TerrainNeighborHeightmaps BuildLinks(bool alignBoundaryHeights) => new()
    {
        Left = LeftData?.m_Heightmap,
        Right = RightData?.m_Heightmap,
        Bottom = BottomData?.m_Heightmap,
        Top = TopData?.m_Heightmap,
        BottomLeft = BottomLeftData?.m_Heightmap,
        BottomRight = BottomRightData?.m_Heightmap,
        TopLeft = TopLeftData?.m_Heightmap,
        TopRight = TopRightData?.m_Heightmap,
        LeftOffsetY = LeftOffsetY,
        RightOffsetY = RightOffsetY,
        BottomOffsetY = BottomOffsetY,
        TopOffsetY = TopOffsetY,
        BottomLeftOffsetY = BottomLeftOffsetY,
        BottomRightOffsetY = BottomRightOffsetY,
        TopLeftOffsetY = TopLeftOffsetY,
        TopRightOffsetY = TopRightOffsetY,
        AlignBoundaryHeights = alignBoundaryHeights
    };
}

/// <summary>
/// Connects adjacent terrain tiles using Unity grouping/auto-connect rules and matching
/// world-space borders so heights, central-difference normals, and LOD transitions remain
/// continuous across tile boundaries.
/// </summary>
internal sealed class Scene3DTerrainNeighborGraph
{
    private readonly TerrainTileNode[] _tiles;
    private readonly Matrix4x4[] _invWorldMatrices;
    private readonly TerrainTileNeighbors[] _neighbors;
    private readonly float[][] _cachedLodErrors;
    private readonly bool _isRightHandedWorld;

    public int TileCount => _tiles.Length;
    public bool IsRightHandedWorld => _isRightHandedWorld;

    private Scene3DTerrainNeighborGraph(
        TerrainTileNode[] tiles,
        Matrix4x4[] invWorldMatrices,
        TerrainTileNeighbors[] neighbors,
        bool isRightHandedWorld)
    {
        _tiles = tiles;
        _invWorldMatrices = invWorldMatrices;
        _neighbors = neighbors;
        _cachedLodErrors = new float[tiles.Length][];
        _isRightHandedWorld = isRightHandedWorld;
    }

    public static Scene3DTerrainNeighborGraph Build(
        IReadOnlyList<TerrainTileNode> tiles,
        bool isRightHandedWorld = true)
    {
        ArgumentNullException.ThrowIfNull(tiles);

        int count = tiles.Count;
        var tileArr = new TerrainTileNode[count];
        var invArr = new Matrix4x4[count];
        var sizes = new Vector3[count];
        var valid = new bool[count];

        var leftMid = new Vector3[count];
        var rightMid = new Vector3[count];
        var bottomMid = new Vector3[count];
        var topMid = new Vector3[count];
        var axisX = new Vector3[count];
        var axisZ = new Vector3[count];

        for (int i = 0; i < count; i++)
        {
            var t = tiles[i];
            tileArr[i] = t;
            if (t?.Data is not { HasValidHeightmap: true, IsTruncated: false })
            {
                invArr[i] = Matrix4x4.Identity;
                continue;
            }

            if (!Matrix4x4.Invert(t.WorldMatrix, out var inv))
            {
                inv = Matrix4x4.Identity;
            }
            invArr[i] = inv;
            var rawSize = t.Data.m_Heightmap.TerrainSize;
            var size = new Vector3(rawSize.X, rawSize.Y, rawSize.Z);
            sizes[i] = size;
            valid[i] = size.X > 0f && size.Z > 0f;
            if (!valid[i])
            {
                continue;
            }

            float xMid = isRightHandedWorld ? -size.X * 0.5f : size.X * 0.5f;
            float zMid = 0.5f * size.Z;

            // Unity LH Left is x=0 (RH x=0), Right is x=SizeX (RH x=-SizeX).
            Vector3 localLeftMid = new(0f, 0f, zMid);
            Vector3 localRightMid = new(isRightHandedWorld ? -size.X : size.X, 0f, zMid);
            Vector3 localBottomMid = new(xMid, 0f, 0f);
            Vector3 localTopMid = new(xMid, 0f, size.Z);

            leftMid[i] = Vector3.Transform(localLeftMid, t.WorldMatrix);
            rightMid[i] = Vector3.Transform(localRightMid, t.WorldMatrix);
            bottomMid[i] = Vector3.Transform(localBottomMid, t.WorldMatrix);
            topMid[i] = Vector3.Transform(localTopMid, t.WorldMatrix);

            var wx = Vector3.TransformNormal(isRightHandedWorld ? -Vector3.UnitX : Vector3.UnitX, t.WorldMatrix);
            var wz = Vector3.TransformNormal(Vector3.UnitZ, t.WorldMatrix);
            axisX[i] = NormalizeXz(wx);
            axisZ[i] = NormalizeXz(wz);
        }

        var neighborArr = new TerrainTileNeighbors[count];
        for (int i = 0; i < count; i++)
        {
            if (!valid[i])
            {
                neighborArr[i] = new TerrainTileNeighbors();
                continue;
            }

            var a = tileArr[i];
            int leftIdx = -1, rightIdx = -1, bottomIdx = -1, topIdx = -1;
            float leftErr = float.PositiveInfinity, rightErr = float.PositiveInfinity;
            float bottomErr = float.PositiveInfinity, topErr = float.PositiveInfinity;

            for (int j = 0; j < count; j++)
            {
                if (i == j || !valid[j]) continue;
                var b = tileArr[j];

                bool compatibleGroup = a.GroupingId == b.GroupingId
                    || (a.AllowAutoConnect && b.AllowAutoConnect);
                if (!compatibleGroup) continue;

                // Require matching tile orientation before snapping opposite borders.
                if (Vector2.Dot(new(axisX[i].X, axisX[i].Z), new(axisX[j].X, axisX[j].Z)) < 0.99f
                    || Vector2.Dot(new(axisZ[i].X, axisZ[i].Z), new(axisZ[j].X, axisZ[j].Z)) < 0.99f)
                {
                    continue;
                }

                float tolX = MathF.Max(1e-3f, MathF.Min(sizes[i].X, sizes[j].X) * 0.02f);
                float tolZ = MathF.Max(1e-3f, MathF.Min(sizes[i].Z, sizes[j].Z) * 0.02f);
                float tol = MathF.Max(tolX, tolZ);

                float dRight = DistanceXz(rightMid[i], leftMid[j]);
                if (dRight <= tol && dRight < rightErr && MathF.Abs(sizes[i].Z - sizes[j].Z) <= tolZ * 2f)
                {
                    rightIdx = j;
                    rightErr = dRight;
                }

                float dLeft = DistanceXz(leftMid[i], rightMid[j]);
                if (dLeft <= tol && dLeft < leftErr && MathF.Abs(sizes[i].Z - sizes[j].Z) <= tolZ * 2f)
                {
                    leftIdx = j;
                    leftErr = dLeft;
                }

                float dTop = DistanceXz(topMid[i], bottomMid[j]);
                if (dTop <= tol && dTop < topErr && MathF.Abs(sizes[i].X - sizes[j].X) <= tolX * 2f)
                {
                    topIdx = j;
                    topErr = dTop;
                }

                float dBottom = DistanceXz(bottomMid[i], topMid[j]);
                if (dBottom <= tol && dBottom < bottomErr && MathF.Abs(sizes[i].X - sizes[j].X) <= tolX * 2f)
                {
                    bottomIdx = j;
                    bottomErr = dBottom;
                }
            }

            float baseY = a.WorldMatrix.Translation.Y;
            neighborArr[i] = new TerrainTileNeighbors
            {
                LeftIndex = leftIdx,
                RightIndex = rightIdx,
                BottomIndex = bottomIdx,
                TopIndex = topIdx,
                LeftData = leftIdx >= 0 ? tileArr[leftIdx].Data : null,
                RightData = rightIdx >= 0 ? tileArr[rightIdx].Data : null,
                BottomData = bottomIdx >= 0 ? tileArr[bottomIdx].Data : null,
                TopData = topIdx >= 0 ? tileArr[topIdx].Data : null,
                LeftOffsetY = leftIdx >= 0 ? tileArr[leftIdx].WorldMatrix.Translation.Y - baseY : 0f,
                RightOffsetY = rightIdx >= 0 ? tileArr[rightIdx].WorldMatrix.Translation.Y - baseY : 0f,
                BottomOffsetY = bottomIdx >= 0 ? tileArr[bottomIdx].WorldMatrix.Translation.Y - baseY : 0f,
                TopOffsetY = topIdx >= 0 ? tileArr[topIdx].WorldMatrix.Translation.Y - baseY : 0f
            };
        }

        for (int i = 0; i < count; i++)
        {
            var n = neighborArr[i];
            if (!valid[i]) continue;
            float baseY = tileArr[i].WorldMatrix.Translation.Y;

            int bl = n.LeftIndex >= 0 ? neighborArr[n.LeftIndex].BottomIndex : -1;
            if (bl < 0 && n.BottomIndex >= 0) bl = neighborArr[n.BottomIndex].LeftIndex;
            if (bl >= 0 && bl != i)
            {
                n.BottomLeftIndex = bl;
                n.BottomLeftData = tileArr[bl].Data;
                n.BottomLeftOffsetY = tileArr[bl].WorldMatrix.Translation.Y - baseY;
            }

            int br = n.RightIndex >= 0 ? neighborArr[n.RightIndex].BottomIndex : -1;
            if (br < 0 && n.BottomIndex >= 0) br = neighborArr[n.BottomIndex].RightIndex;
            if (br >= 0 && br != i)
            {
                n.BottomRightIndex = br;
                n.BottomRightData = tileArr[br].Data;
                n.BottomRightOffsetY = tileArr[br].WorldMatrix.Translation.Y - baseY;
            }

            int tl = n.LeftIndex >= 0 ? neighborArr[n.LeftIndex].TopIndex : -1;
            if (tl < 0 && n.TopIndex >= 0) tl = neighborArr[n.TopIndex].LeftIndex;
            if (tl >= 0 && tl != i)
            {
                n.TopLeftIndex = tl;
                n.TopLeftData = tileArr[tl].Data;
                n.TopLeftOffsetY = tileArr[tl].WorldMatrix.Translation.Y - baseY;
            }

            int tr = n.RightIndex >= 0 ? neighborArr[n.RightIndex].TopIndex : -1;
            if (tr < 0 && n.TopIndex >= 0) tr = neighborArr[n.TopIndex].RightIndex;
            if (tr >= 0 && tr != i)
            {
                n.TopRightIndex = tr;
                n.TopRightData = tileArr[tr].Data;
                n.TopRightOffsetY = tileArr[tr].WorldMatrix.Translation.Y - baseY;
            }
        }

        return new Scene3DTerrainNeighborGraph(tileArr, invArr, neighborArr, isRightHandedWorld);
    }

    public static Scene3DTerrainNeighborGraph BuildFromUnityPositions(
        IReadOnlyList<(int Index, TerrainData Data, Vector3 UnityPosition, int GroupingId, bool AllowAutoConnect, float HeightmapPixelError, int MinLodSimplification, int MaxLod)> tiles)
    {
        var nodes = new TerrainTileNode[tiles.Count];
        for (int i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            nodes[i] = new TerrainTileNode(
                t.Index,
                t.Data,
                Matrix4x4.CreateTranslation(t.UnityPosition),
                t.GroupingId,
                t.AllowAutoConnect,
                t.HeightmapPixelError,
                t.MinLodSimplification,
                t.MaxLod);
        }
        return Build(nodes, isRightHandedWorld: false);
    }

    public TerrainTileNeighbors GetNeighbors(int tileIndex) =>
        (uint)tileIndex < (uint)_neighbors.Length
            ? _neighbors[tileIndex]
            : new TerrainTileNeighbors();

    public TerrainNeighborHeightmaps? GetNeighborHeightmaps(int tileIndex, bool alignBoundaryHeights = true) =>
        (uint)tileIndex < (uint)_neighbors.Length
            ? _neighbors[tileIndex].ToHeightmapLinks(alignBoundaryHeights)
            : null;

    public int SelectTileLodLevel(
        int tileIndex,
        Vector3 cameraWorldPos,
        float viewportHeightPixels,
        float verticalFovRadians,
        bool enableLod,
        int maxLodOverride = -1,
        int maxPatchCells = 256)
    {
        if (!enableLod || (uint)tileIndex >= (uint)_tiles.Length)
        {
            return 0;
        }

        var tile = _tiles[tileIndex];
        if (tile.Data is not { HasValidHeightmap: true })
        {
            return 0;
        }

        var hm = tile.Data.m_Heightmap;
        var errors = GetOrComputeLodErrors(tileIndex, hm);
        int maxPatchLevel = ComputeMaxPatchLodLevel(hm, maxPatchCells);
        int maxAvailable = Math.Min(errors.Length - 1, maxPatchLevel);
        if (maxAvailable <= 0)
        {
            return 0;
        }

        int maxLod = maxLodOverride >= 0
            ? Math.Min(maxAvailable, maxLodOverride)
            : maxAvailable;
        // Unity HeightmapMaximumLOD skips LODs 0..N-1 when LOD is enabled (0 allows full LOD0).
        int minLodFloor = Math.Max(tile.HeightmapMaximumLod, tile.HeightmapMinimumLodSimplification);
        int minLod = Math.Clamp(minLodFloor, 0, maxLod);

        var size = hm.TerrainSize;
        var localCenter = new Vector3(_isRightHandedWorld ? -size.X * 0.5f : size.X * 0.5f, size.Y * 0.5f, size.Z * 0.5f);
        var worldCenter = Vector3.Transform(localCenter, tile.WorldMatrix);
        var localHalf = new Vector3(size.X * 0.5f, size.Y * 0.5f, size.Z * 0.5f);
        float radius = localHalf.Length();
        float dist = MathF.Max(1e-3f, Vector3.Distance(cameraWorldPos, worldCenter) - radius);

        float safeHeight = float.IsFinite(viewportHeightPixels) && viewportHeightPixels > 1f ? viewportHeightPixels : 1080f;
        float safeFov = float.IsFinite(verticalFovRadians) && verticalFovRadians > 0.01f && verticalFovRadians < MathF.PI - 0.01f
            ? verticalFovRadians
            : MathF.PI / 3f;
        float projScale = safeHeight / (2f * MathF.Tan(safeFov * 0.5f));
        float targetPixelError = float.IsFinite(tile.HeightmapPixelError) && tile.HeightmapPixelError > 0f
            ? tile.HeightmapPixelError
            : 5f;

        int chosen = minLod;
        for (int level = minLod + 1; level <= maxLod; level++)
        {
            float screenError = (errors[level] * projScale) / dist;
            if (screenError <= targetPixelError)
            {
                chosen = level;
            }
            else
            {
                break;
            }
        }
        return chosen;
    }

    public TerrainPatchLodSpec[] BuildLodSpecs(int[] tileLods, bool enableLod, bool addTransitionSkirts = false, float skirtDepth = 0f)
    {
        var specs = new TerrainPatchLodSpec[_tiles.Length];
        if (!enableLod)
        {
            return specs;
        }

        for (int i = 0; i < _tiles.Length; i++)
        {
            var n = _neighbors[i];
            int selfLod = (uint)i < (uint)tileLods.Length ? Math.Max(0, tileLods[i]) : 0;
            int leftLod = n.LeftIndex >= 0 && n.LeftIndex < tileLods.Length ? Math.Max(0, tileLods[n.LeftIndex]) : -1;
            int rightLod = n.RightIndex >= 0 && n.RightIndex < tileLods.Length ? Math.Max(0, tileLods[n.RightIndex]) : -1;
            int bottomLod = n.BottomIndex >= 0 && n.BottomIndex < tileLods.Length ? Math.Max(0, tileLods[n.BottomIndex]) : -1;
            int topLod = n.TopIndex >= 0 && n.TopIndex < tileLods.Length ? Math.Max(0, tileLods[n.TopIndex]) : -1;
            specs[i] = new TerrainPatchLodSpec(
                LodLevel: selfLod,
                LeftNeighborLod: leftLod,
                RightNeighborLod: rightLod,
                BottomNeighborLod: bottomLod,
                TopNeighborLod: topLod,
                EnableLod: true,
                AddTransitionSkirts: addTransitionSkirts,
                SkirtDepth: skirtDepth);
        }
        return specs;
    }

    public bool TrySampleWorldHeightAndNormal(
        Vector3 worldPos,
        out float worldY,
        out Vector3 worldNormal,
        out int tileIndex)
    {
        worldY = 0f;
        worldNormal = Vector3.UnitY;
        tileIndex = -1;

        for (int i = 0; i < _tiles.Length; i++)
        {
            var tile = _tiles[i];
            if (tile.Data is not { HasValidHeightmap: true })
            {
                continue;
            }

            var hm = tile.Data.m_Heightmap;
            int w = hm.EffectiveWidth;
            int h = hm.EffectiveHeight;
            int cellsX = w - 1;
            int cellsZ = h - 1;
            var localPos = Vector3.Transform(worldPos, _invWorldMatrices[i]);
            float fx = (_isRightHandedWorld ? -localPos.X : localPos.X) / hm.m_Scale.X;
            float fz = localPos.Z / hm.m_Scale.Z;
            if (fx < 0f || fx > cellsX || fz < 0f || fz > cellsZ)
            {
                continue;
            }

            int gx = Math.Clamp((int)MathF.Floor(fx), 0, cellsX - 1);
            int gz = Math.Clamp((int)MathF.Floor(fz), 0, cellsZ - 1);
            if (hm.m_Holes.Length >= cellsX * cellsZ && hm.m_Holes[gz * cellsX + gx] == 0)
            {
                continue;
            }

            float tx = fx - gx;
            float tz = fz - gz;
            float unit = TerrainMeshConverter.HeightUnit(hm);
            var neighborLinks = _neighbors[i].ToHeightmapLinks(alignBoundaryHeights: true);

            float h00 = SampleVertexHeight(hm, unit, neighborLinks, gx, gz);
            float h10 = SampleVertexHeight(hm, unit, neighborLinks, gx + 1, gz);
            float h01 = SampleVertexHeight(hm, unit, neighborLinks, gx, gz + 1);
            float h11 = SampleVertexHeight(hm, unit, neighborLinks, gx + 1, gz + 1);

            float localY = tx <= tz
                ? h00 + tz * (h01 - h00) + tx * (h11 - h01)
                : h00 + tx * (h10 - h00) + tz * (h11 - h10);

            Vector3 n00 = ComputeCrossTileVertexNormal(hm, unit, neighborLinks, gx, gz, _isRightHandedWorld);
            Vector3 n10 = ComputeCrossTileVertexNormal(hm, unit, neighborLinks, gx + 1, gz, _isRightHandedWorld);
            Vector3 n01 = ComputeCrossTileVertexNormal(hm, unit, neighborLinks, gx, gz + 1, _isRightHandedWorld);
            Vector3 n11 = ComputeCrossTileVertexNormal(hm, unit, neighborLinks, gx + 1, gz + 1, _isRightHandedWorld);

            Vector3 localNormal = tx <= tz
                ? n00 + tz * (n01 - n00) + tx * (n11 - n01)
                : n00 + tx * (n10 - n00) + tz * (n11 - n10);
            if (localNormal.LengthSquared() > 1e-10f)
            {
                localNormal = Vector3.Normalize(localNormal);
            }
            else
            {
                localNormal = Vector3.UnitY;
            }

            var worldPt = Vector3.Transform(new Vector3(localPos.X, localY, localPos.Z), tile.WorldMatrix);
            worldY = worldPt.Y;
            worldNormal = TransformNormalInverseTranspose(localNormal, in _invWorldMatrices[i]);
            tileIndex = i;
            return true;
        }

        return false;
    }

    internal static int ComputeMaxPatchLodLevel(TerrainHeightmap hm, int maxPatchCells)
    {
        int minCells = Math.Max(1, Math.Min(hm.EffectiveWidth - 1, hm.EffectiveHeight - 1));
        if (maxPatchCells > 0)
        {
            minCells = Math.Min(minCells, maxPatchCells);
        }

        int maxLevel = 0;
        for (int s = minCells; s >= 2; s >>= 1)
        {
            maxLevel++;
        }
        return maxLevel;
    }

    internal static float[] ComputeHeightmapLodErrors(TerrainHeightmap hm, int maxPatchCells = 0)
    {
        int w = hm.EffectiveWidth;
        int h = hm.EffectiveHeight;
        int maxLevel = ComputeMaxPatchLodLevel(hm, maxPatchCells);

        var errors = new float[maxLevel + 1];
        float unit = TerrainMeshConverter.HeightUnit(hm);
        var heights = hm.m_Heights;
        for (int level = 1; level <= maxLevel; level++)
        {
            int step = 1 << level;
            float maxErr = 0f;
            for (int z = 0; z < h; z++)
            {
                int z0 = (z / step) * step;
                int z1 = Math.Min(h - 1, z0 + step);
                float tz = z1 > z0 ? (z - z0) / (float)(z1 - z0) : 0f;
                for (int x = 0; x < w; x++)
                {
                    int x0 = (x / step) * step;
                    int x1 = Math.Min(w - 1, x0 + step);
                    float tx = x1 > x0 ? (x - x0) / (float)(x1 - x0) : 0f;

                    float actual = Math.Max((short)0, heights[z * w + x]) * unit;
                    float h00 = Math.Max((short)0, heights[z0 * w + x0]) * unit;
                    float h10 = Math.Max((short)0, heights[z0 * w + x1]) * unit;
                    float h01 = Math.Max((short)0, heights[z1 * w + x0]) * unit;
                    float h11 = Math.Max((short)0, heights[z1 * w + x1]) * unit;

                    float approx = tx <= tz
                        ? h00 + tz * (h01 - h00) + tx * (h11 - h01)
                        : h00 + tx * (h10 - h00) + tz * (h11 - h10);

                    float err = MathF.Abs(actual - approx);
                    if (err > maxErr) maxErr = err;
                }
            }
            errors[level] = maxErr;
        }
        return errors;
    }

    private float[] GetOrComputeLodErrors(int tileIndex, TerrainHeightmap hm)
    {
        var cached = _cachedLodErrors[tileIndex];
        if (cached != null)
        {
            return cached;
        }

        cached = ComputeHeightmapLodErrors(hm);
        _cachedLodErrors[tileIndex] = cached;
        return cached;
    }

    private static float SampleVertexHeight(
        TerrainHeightmap hm,
        float unit,
        TerrainNeighborHeightmaps? neighbors,
        int x,
        int z)
    {
        int w = hm.EffectiveWidth;
        int h = hm.EffectiveHeight;
        int cx = Math.Clamp(x, 0, w - 1);
        int cz = Math.Clamp(z, 0, h - 1);
        double sum = Math.Max((short)0, hm.m_Heights[cz * w + cx]) * unit;
        int count = 1;

        if (neighbors != null)
        {
            float uNorm = w > 1 ? cx / (float)(w - 1) : 0f;
            float vNorm = h > 1 ? cz / (float)(h - 1) : 0f;
            if (cx == 0 && neighbors.Left is { HasValidHeightmap: true } left)
            {
                sum += SampleBilinear(left, neighbors.LeftOffsetY, 1f, vNorm);
                count++;
            }
            else if (cx == w - 1 && neighbors.Right is { HasValidHeightmap: true } right)
            {
                sum += SampleBilinear(right, neighbors.RightOffsetY, 0f, vNorm);
                count++;
            }
            if (cz == 0 && neighbors.Bottom is { HasValidHeightmap: true } bottom)
            {
                sum += SampleBilinear(bottom, neighbors.BottomOffsetY, uNorm, 1f);
                count++;
            }
            else if (cz == h - 1 && neighbors.Top is { HasValidHeightmap: true } top)
            {
                sum += SampleBilinear(top, neighbors.TopOffsetY, uNorm, 0f);
                count++;
            }
            if (cx == 0 && cz == 0 && neighbors.BottomLeft is { HasValidHeightmap: true } bottomLeft)
            {
                sum += SampleBilinear(bottomLeft, neighbors.BottomLeftOffsetY, 1f, 1f);
                count++;
            }
            else if (cx == w - 1 && cz == 0 && neighbors.BottomRight is { HasValidHeightmap: true } bottomRight)
            {
                sum += SampleBilinear(bottomRight, neighbors.BottomRightOffsetY, 0f, 1f);
                count++;
            }
            else if (cx == 0 && cz == h - 1 && neighbors.TopLeft is { HasValidHeightmap: true } topLeft)
            {
                sum += SampleBilinear(topLeft, neighbors.TopLeftOffsetY, 1f, 0f);
                count++;
            }
            else if (cx == w - 1 && cz == h - 1 && neighbors.TopRight is { HasValidHeightmap: true } topRight)
            {
                sum += SampleBilinear(topRight, neighbors.TopRightOffsetY, 0f, 0f);
                count++;
            }
        }
        return (float)(sum / count);
    }

    private static Vector3 ComputeCrossTileVertexNormal(
        TerrainHeightmap hm,
        float unit,
        TerrainNeighborHeightmaps? neighbors,
        int x,
        int z,
        bool isRightHanded)
    {
        float hL = SampleCrossTile(hm, unit, neighbors, x - 1, z, isX: true, out float dL);
        float hR = SampleCrossTile(hm, unit, neighbors, x + 1, z, isX: true, out float dR);
        float hB = SampleCrossTile(hm, unit, neighbors, x, z - 1, isX: false, out float dB);
        float hT = SampleCrossTile(hm, unit, neighbors, x, z + 1, isX: false, out float dT);

        float spanX = dL + dR;
        float spanZ = dB + dT;
        float dhdxLh = spanX > 1e-6f ? (hR - hL) / spanX : 0f;
        float dhdz = spanZ > 1e-6f ? (hT - hB) / spanZ : 0f;
        float nx = isRightHanded ? dhdxLh : -dhdxLh;
        float nz = -dhdz;
        var n = new Vector3(nx, 1f, nz);
        float lenSq = n.LengthSquared();
        return lenSq > 1e-10f ? n / MathF.Sqrt(lenSq) : Vector3.UnitY;
    }

    private static float SampleCrossTile(
        TerrainHeightmap hm,
        float unit,
        TerrainNeighborHeightmaps? neighbors,
        int x,
        int z,
        bool isX,
        out float distance)
    {
        int w = hm.EffectiveWidth;
        int h = hm.EffectiveHeight;
        bool alignBorders = neighbors != null && neighbors.AlignBoundaryHeights;
        if (x < 0)
        {
            if (neighbors?.Left is { HasValidHeightmap: true } left)
            {
                distance = left.m_Scale.X;
                float u = left.EffectiveWidth > 1 ? (left.EffectiveWidth - 2) / (float)(left.EffectiveWidth - 1) : 0f;
                float v = h > 1 ? Math.Clamp(z, 0, h - 1) / (float)(h - 1) : 0f;
                double sum = SampleBilinear(left, neighbors.LeftOffsetY, u, v);
                int count = 1;
                if (alignBorders && z == 0 && neighbors.BottomLeft is { HasValidHeightmap: true } bl)
                {
                    float uBl = bl.EffectiveWidth > 1 ? (bl.EffectiveWidth - 2) / (float)(bl.EffectiveWidth - 1) : 0f;
                    sum += SampleBilinear(bl, neighbors.BottomLeftOffsetY, uBl, 1f);
                    count++;
                }
                else if (alignBorders && z == h - 1 && neighbors.TopLeft is { HasValidHeightmap: true } tl)
                {
                    float uTl = tl.EffectiveWidth > 1 ? (tl.EffectiveWidth - 2) / (float)(tl.EffectiveWidth - 1) : 0f;
                    sum += SampleBilinear(tl, neighbors.TopLeftOffsetY, uTl, 0f);
                    count++;
                }
                return (float)(sum / count);
            }
            distance = 0f;
            return SampleVertexHeight(hm, unit, neighbors, 0, z);
        }
        if (x >= w)
        {
            if (neighbors?.Right is { HasValidHeightmap: true } right)
            {
                distance = right.m_Scale.X;
                float u = right.EffectiveWidth > 1 ? 1f / (right.EffectiveWidth - 1) : 0f;
                float v = h > 1 ? Math.Clamp(z, 0, h - 1) / (float)(h - 1) : 0f;
                double sum = SampleBilinear(right, neighbors.RightOffsetY, u, v);
                int count = 1;
                if (alignBorders && z == 0 && neighbors.BottomRight is { HasValidHeightmap: true } br)
                {
                    float uBr = br.EffectiveWidth > 1 ? 1f / (br.EffectiveWidth - 1) : 0f;
                    sum += SampleBilinear(br, neighbors.BottomRightOffsetY, uBr, 1f);
                    count++;
                }
                else if (alignBorders && z == h - 1 && neighbors.TopRight is { HasValidHeightmap: true } tr)
                {
                    float uTr = tr.EffectiveWidth > 1 ? 1f / (tr.EffectiveWidth - 1) : 0f;
                    sum += SampleBilinear(tr, neighbors.TopRightOffsetY, uTr, 0f);
                    count++;
                }
                return (float)(sum / count);
            }
            distance = 0f;
            return SampleVertexHeight(hm, unit, neighbors, w - 1, z);
        }
        if (z < 0)
        {
            if (neighbors?.Bottom is { HasValidHeightmap: true } bottom)
            {
                distance = bottom.m_Scale.Z;
                float u = w > 1 ? Math.Clamp(x, 0, w - 1) / (float)(w - 1) : 0f;
                float v = bottom.EffectiveHeight > 1 ? (bottom.EffectiveHeight - 2) / (float)(bottom.EffectiveHeight - 1) : 0f;
                double sum = SampleBilinear(bottom, neighbors.BottomOffsetY, u, v);
                int count = 1;
                if (alignBorders && x == 0 && neighbors.BottomLeft is { HasValidHeightmap: true } bl)
                {
                    float vBl = bl.EffectiveHeight > 1 ? (bl.EffectiveHeight - 2) / (float)(bl.EffectiveHeight - 1) : 0f;
                    sum += SampleBilinear(bl, neighbors.BottomLeftOffsetY, 1f, vBl);
                    count++;
                }
                else if (alignBorders && x == w - 1 && neighbors.BottomRight is { HasValidHeightmap: true } br)
                {
                    float vBr = br.EffectiveHeight > 1 ? (br.EffectiveHeight - 2) / (float)(br.EffectiveHeight - 1) : 0f;
                    sum += SampleBilinear(br, neighbors.BottomRightOffsetY, 0f, vBr);
                    count++;
                }
                return (float)(sum / count);
            }
            distance = 0f;
            return SampleVertexHeight(hm, unit, neighbors, x, 0);
        }
        if (z >= h)
        {
            if (neighbors?.Top is { HasValidHeightmap: true } top)
            {
                distance = top.m_Scale.Z;
                float u = w > 1 ? Math.Clamp(x, 0, w - 1) / (float)(w - 1) : 0f;
                float v = top.EffectiveHeight > 1 ? 1f / (top.EffectiveHeight - 1) : 0f;
                double sum = SampleBilinear(top, neighbors.TopOffsetY, u, v);
                int count = 1;
                if (alignBorders && x == 0 && neighbors.TopLeft is { HasValidHeightmap: true } tl)
                {
                    float vTl = tl.EffectiveHeight > 1 ? 1f / (tl.EffectiveHeight - 1) : 0f;
                    sum += SampleBilinear(tl, neighbors.TopLeftOffsetY, 1f, vTl);
                    count++;
                }
                else if (alignBorders && x == w - 1 && neighbors.TopRight is { HasValidHeightmap: true } tr)
                {
                    float vTr = tr.EffectiveHeight > 1 ? 1f / (tr.EffectiveHeight - 1) : 0f;
                    sum += SampleBilinear(tr, neighbors.TopRightOffsetY, 0f, vTr);
                    count++;
                }
                return (float)(sum / count);
            }
            distance = 0f;
            return SampleVertexHeight(hm, unit, neighbors, x, h - 1);
        }
        distance = isX ? hm.m_Scale.X : hm.m_Scale.Z;
        return alignBorders
            ? SampleVertexHeight(hm, unit, neighbors, x, z)
            : Math.Max((short)0, hm.m_Heights[z * w + x]) * unit;
    }

    private static float SampleBilinear(TerrainHeightmap hm, float offsetY, float uNorm, float vNorm)
    {
        int w = hm.EffectiveWidth;
        int h = hm.EffectiveHeight;
        float unit = TerrainMeshConverter.HeightUnit(hm);
        float fx = Math.Clamp(uNorm, 0f, 1f) * (w - 1);
        float fz = Math.Clamp(vNorm, 0f, 1f) * (h - 1);
        int x0 = (int)fx;
        int x1 = Math.Min(w - 1, x0 + 1);
        int z0 = (int)fz;
        int z1 = Math.Min(h - 1, z0 + 1);
        float tx = fx - x0;
        float tz = fz - z0;
        var data = hm.m_Heights;
        float h00 = Math.Max((short)0, data[z0 * w + x0]) * unit;
        float h10 = Math.Max((short)0, data[z0 * w + x1]) * unit;
        float h01 = Math.Max((short)0, data[z1 * w + x0]) * unit;
        float h11 = Math.Max((short)0, data[z1 * w + x1]) * unit;
        float row0 = h00 + (h10 - h00) * tx;
        float row1 = h01 + (h11 - h01) * tx;
        return row0 + (row1 - row0) * tz + offsetY;
    }

    private static Vector3 NormalizeXz(Vector3 v)
    {
        float len = MathF.Sqrt(v.X * v.X + v.Z * v.Z);
        return len > 1e-6f ? new Vector3(v.X / len, 0f, v.Z / len) : Vector3.UnitX;
    }

    private static float DistanceXz(Vector3 a, Vector3 b)
    {
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private static Vector3 TransformNormalInverseTranspose(Vector3 localNormal, in Matrix4x4 invWorld)
    {
        var n = new Vector3(
            localNormal.X * invWorld.M11 + localNormal.Y * invWorld.M12 + localNormal.Z * invWorld.M13,
            localNormal.X * invWorld.M21 + localNormal.Y * invWorld.M22 + localNormal.Z * invWorld.M23,
            localNormal.X * invWorld.M31 + localNormal.Y * invWorld.M32 + localNormal.Z * invWorld.M33);
        float lenSq = n.LengthSquared();
        return lenSq > 1e-12f ? n / MathF.Sqrt(lenSq) : Vector3.UnitY;
    }
}
