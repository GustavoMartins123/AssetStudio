using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio
{
    public readonly record struct TerrainPatch(int X, int Z, int Width, int Height);

    public sealed record TerrainPaintLayer(SerializedFile File, PPtr<Texture2D> Diffuse, PPtr<Texture2D>? Normal,
        PPtr<Texture2D>? Mask, Vector2 TileSize, Vector2 TileOffset, float Metallic, float Smoothness, float NormalScale,
        Vector4 DiffuseMin, Vector4 DiffuseMax, Vector4 MaskMin, Vector4 MaskMax)
    {
        public bool SmoothnessFromDiffuseAlpha { get; init; }
        public Color Specular { get; init; } = new Color(0f, 0f, 0f, 1f);
    }

    public sealed class TerrainNeighborHeightmaps
    {
        public TerrainHeightmap? Left { get; init; }
        public TerrainHeightmap? Right { get; init; }
        public TerrainHeightmap? Bottom { get; init; }
        public TerrainHeightmap? Top { get; init; }
        public TerrainHeightmap? BottomLeft { get; init; }
        public TerrainHeightmap? BottomRight { get; init; }
        public TerrainHeightmap? TopLeft { get; init; }
        public TerrainHeightmap? TopRight { get; init; }
        public float LeftOffsetY { get; init; }
        public float RightOffsetY { get; init; }
        public float BottomOffsetY { get; init; }
        public float TopOffsetY { get; init; }
        public float BottomLeftOffsetY { get; init; }
        public float BottomRightOffsetY { get; init; }
        public float TopLeftOffsetY { get; init; }
        public float TopRightOffsetY { get; init; }
        public bool AlignBoundaryHeights { get; init; } = true;
    }

    public readonly record struct TerrainPatchLodSpec(
        int LodLevel = 0,
        int LeftNeighborLod = -1,
        int RightNeighborLod = -1,
        int BottomNeighborLod = -1,
        int TopNeighborLod = -1,
        bool EnableLod = false,
        bool AddTransitionSkirts = false,
        float SkirtDepth = 0f);

    public sealed class TerrainConversionOptions
    {
        public int MaxGridResolution { get; init; } = TerrainMeshConverter.DefaultMaxGridResolution;
        public int MaxBakedTextureSize { get; init; } = TerrainMeshConverter.DefaultMaxBakedTextureSize;
        public ImageFormat ImageFormat { get; init; } = ImageFormat.Png;
        public bool CompositeSplatmap { get; init; } = true;
        public bool CompositeNormalMap { get; init; } = true;
        public bool CompositeMaskMap { get; init; } = true;
        public bool GenerateTangents { get; init; } = true;
    }

    public sealed class TerrainMeshData
    {
        public required Vector3[] Positions { get; init; }
        public required Vector3[] Normals { get; init; }
        public Vector4[]? Tangents { get; init; }
        public required Vector2[] UVs { get; init; }
        public required int[] Indices { get; init; }
        public int GridWidth { get; init; }
        public int GridHeight { get; init; }
        public int SourceWidth { get; init; }
        public int SourceHeight { get; init; }
        public Vector3 TerrainSize { get; init; }
        public int SkippedHoleCellCount { get; init; }
        public byte[]? BakedAlbedoBytes { get; init; }
        public int BakedAlbedoWidth { get; init; }
        public int BakedAlbedoHeight { get; init; }
        public byte[]? BakedNormalBytes { get; init; }
        public int BakedNormalWidth { get; init; }
        public int BakedNormalHeight { get; init; }
        public byte[]? BakedMaskMapBytes { get; init; }
        public int BakedMaskMapWidth { get; init; }
        public int BakedMaskMapHeight { get; init; }
        public float AverageMetallic { get; init; }
        public float AverageSmoothness { get; init; }
        public bool HasCustomPbrScalars { get; init; }
        public int CompositedLayerCount { get; init; }
        public int NormalLayerCount { get; init; }
        public int MaskLayerCount { get; init; }
    }

    public sealed class TerrainConversionResult
    {
        public required ImportedMesh Mesh { get; init; }
        public required ImportedMaterial Material { get; init; }
        public ImportedTexture? Texture { get; init; }
        public ImportedTexture? NormalTexture { get; init; }
        public ImportedTexture? MaskTexture { get; init; }
        public required TerrainMeshData MeshData { get; init; }
    }

    /// <summary>
    /// Converts Unity <see cref="Terrain"/> / <see cref="TerrainData"/> heightmaps, hole masks, and
    /// multi-layer splatmaps into bounded indexed triangle geometry and optional baked albedo textures.
    /// </summary>
    public static class TerrainMeshConverter
    {
        public const int DefaultMaxGridResolution = 257;
        public const int MinGridResolution = 2;
        public const int DefaultMaxBakedTextureSize = 1024;

        private static readonly System.Threading.AsyncLocal<List<ImportedTexture>?> ScopedAuxiliaryTextureSink = new();

        internal static IDisposable PushAuxiliaryTextureSink(List<ImportedTexture> sink)
        {
            var previous = ScopedAuxiliaryTextureSink.Value;
            ScopedAuxiliaryTextureSink.Value = sink;
            return new AuxiliaryTextureSinkScope(previous);
        }

        private sealed class AuxiliaryTextureSinkScope : IDisposable
        {
            private readonly List<ImportedTexture>? _previous;
            private bool _disposed;

            public AuxiliaryTextureSinkScope(List<ImportedTexture>? previous) => _previous = previous;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                ScopedAuxiliaryTextureSink.Value = _previous;
            }
        }

        private sealed class DecodedSplatLayer
        {
            public required byte[] BgraPixels { get; init; }
            public required int Width { get; init; }
            public required int Height { get; init; }
            public required Vector2 TileSize { get; init; }
            public required Vector2 TileOffset { get; init; }
        }

        public sealed class CompositedPaintChannels
        {
            public required byte[] AlbedoBgra { get; init; }
            public required int Width { get; init; }
            public required int Height { get; init; }
            public byte[]? NormalBgra { get; init; }
            public byte[]? MaskBgra { get; init; }
            public float AverageMetallic { get; init; }
            public float AverageSmoothness { get; init; }
            public bool HasCustomPbrScalars { get; init; }
            public int NormalLayerCount { get; init; }
            public int MaskLayerCount { get; init; }
        }

        /// <summary>
        /// Builds Unity left-handed local-space terrain geometry, analytical normals, UVs, hole-filtered
        /// triangle indices, and optional composited splatmap albedo image bytes.
        /// </summary>
        public static TerrainMeshData? BuildTerrainMeshData(
            TerrainData data,
            TerrainConversionOptions? options = null,
            Func<PPtr<Texture2D>, Texture2D?>? textureResolver = null,
            Func<PPtr<TerrainLayer>, TerrainLayer?>? layerResolver = null,
            TerrainPatch? patch = null) =>
            BuildTerrainMeshData(data, options, textureResolver, layerResolver, patch, neighbors: null, lodSpec: default);

        public static TerrainMeshData? BuildTerrainMeshData(
            TerrainData data,
            TerrainConversionOptions? options,
            Func<PPtr<Texture2D>, Texture2D?>? textureResolver,
            Func<PPtr<TerrainLayer>, TerrainLayer?>? layerResolver,
            TerrainPatch? patch,
            TerrainNeighborHeightmaps? neighbors,
            TerrainPatchLodSpec lodSpec = default)
        {
            if (data == null || !data.HasValidHeightmap)
            {
                return null;
            }

            var opts = options ?? new TerrainConversionOptions();
            var hm = data.m_Heightmap;
            int srcW = hm.EffectiveWidth;
            int srcH = hm.EffectiveHeight;
            var rawHeights = hm.m_Heights;
            var scale = hm.m_Scale;

            var region = patch ?? new TerrainPatch(0, 0, srcW, srcH);
            if (region.Width < 2 || region.Height < 2 || region.X < 0 || region.Z < 0 ||
                region.X > srcW - region.Width || region.Z > srcH - region.Height)
                throw new ArgumentOutOfRangeException(nameof(patch));

            int regionCellsX = region.Width - 1;
            int regionCellsZ = region.Height - 1;
            bool useLod = lodSpec.EnableLod;
            int effectiveLodLevel = 0;
            int gridW;
            int gridH;
            int lodStep = 1;

            if (useLod && lodSpec.LodLevel > 0)
            {
                int desiredStep = lodSpec.LodLevel >= 30 ? int.MaxValue : (1 << lodSpec.LodLevel);
                int maxStep = Math.Max(1, Math.Min(regionCellsX, regionCellsZ));
                lodStep = Math.Min(desiredStep, maxStep);
                effectiveLodLevel = BitOperationsLog2Floor(lodStep);
                gridW = Math.Max(MinGridResolution, (regionCellsX + lodStep - 1) / lodStep + 1);
                gridH = Math.Max(MinGridResolution, (regionCellsZ + lodStep - 1) / lodStep + 1);
            }
            else
            {
                int maxGridRes = opts.MaxGridResolution <= 0
                    ? Math.Max(region.Width, region.Height)
                    : Math.Max(MinGridResolution, opts.MaxGridResolution);
                gridW = Math.Min(region.Width, maxGridRes);
                gridH = Math.Min(region.Height, maxGridRes);
            }

            float terrainSizeX = (srcW - 1) * scale.X;
            float terrainSizeY = scale.Y;
            float terrainSizeZ = (srcH - 1) * scale.Z;
            var terrainSize = new Vector3(terrainSizeX, terrainSizeY, terrainSizeZ);

            float invDenomTimesScaleY = HeightUnit(hm);
            float leftUnit = neighbors?.Left is { HasValidHeightmap: true } ln ? HeightUnit(ln) : 0f;
            float rightUnit = neighbors?.Right is { HasValidHeightmap: true } rn ? HeightUnit(rn) : 0f;
            float bottomUnit = neighbors?.Bottom is { HasValidHeightmap: true } bn ? HeightUnit(bn) : 0f;
            float topUnit = neighbors?.Top is { HasValidHeightmap: true } tn ? HeightUnit(tn) : 0f;
            float bottomLeftUnit = neighbors?.BottomLeft is { HasValidHeightmap: true } bln ? HeightUnit(bln) : 0f;
            float bottomRightUnit = neighbors?.BottomRight is { HasValidHeightmap: true } brn ? HeightUnit(brn) : 0f;
            float topLeftUnit = neighbors?.TopLeft is { HasValidHeightmap: true } tln ? HeightUnit(tln) : 0f;
            float topRightUnit = neighbors?.TopRight is { HasValidHeightmap: true } trn ? HeightUnit(trn) : 0f;

            int vertCount = gridW * gridH;
            var gridHeights = new float[vertCount];
            var positions = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];

            float invGridWm1 = 1f / (gridW - 1);
            float invGridHm1 = 1f / (gridH - 1);
            float cellSizeX = regionCellsX * scale.X * invGridWm1;
            float cellSizeZ = regionCellsZ * scale.Z * invGridHm1;
            bool exactResolution = gridW == region.Width && gridH == region.Height;
            bool steppedResolution = useLod && lodSpec.LodLevel > 0;
            bool alignBorders = neighbors != null && neighbors.AlignBoundaryHeights;

            int[]? srcXCoords = steppedResolution ? new int[gridW] : null;
            int[]? srcZCoords = steppedResolution ? new int[gridH] : null;
            if (steppedResolution)
            {
                for (int gx = 0; gx < gridW; gx++)
                {
                    srcXCoords![gx] = gx == gridW - 1 ? region.X + regionCellsX : Math.Min(region.X + regionCellsX, region.X + gx * lodStep);
                }
                for (int gz = 0; gz < gridH; gz++)
                {
                    srcZCoords![gz] = gz == gridH - 1 ? region.Z + regionCellsZ : Math.Min(region.Z + regionCellsZ, region.Z + gz * lodStep);
                }
            }

            for (int gz = 0; gz < gridH; gz++)
            {
                float srcZf = steppedResolution
                    ? srcZCoords![gz]
                    : (region.Z + (exactResolution ? gz : gz * invGridHm1 * regionCellsZ));
                float v = srcZf / (srcH - 1);
                float worldZ = srcZf * scale.Z;
                int sz0 = (int)srcZf;
                int sz1 = Math.Min(srcH - 1, sz0 + 1);
                float tz = srcZf - sz0;

                int rowOffset = gz * gridW;
                int srcRow0 = sz0 * srcW;
                int srcRow1 = sz1 * srcW;

                for (int gx = 0; gx < gridW; gx++)
                {
                    float srcXf = steppedResolution
                        ? srcXCoords![gx]
                        : (region.X + (exactResolution ? gx : gx * invGridWm1 * regionCellsX));
                    float u = srcXf / (srcW - 1);
                    float worldX = srcXf * scale.X;
                    float y;

                    if (exactResolution)
                    {
                        int ix = region.X + gx;
                        int iz = region.Z + gz;
                        y = SampleAlignedBorderHeight(ix, iz);
                    }
                    else if (steppedResolution)
                    {
                        int ix = srcXCoords![gx];
                        int iz = srcZCoords![gz];
                        y = SampleAlignedBorderHeight(ix, iz);
                    }
                    else
                    {
                        int sx0 = (int)srcXf;
                        int sx1 = Math.Min(srcW - 1, sx0 + 1);
                        float tx = srcXf - sx0;

                        float h00 = SampleAlignedBorderHeight(sx0, sz0);
                        float h10 = SampleAlignedBorderHeight(sx1, sz0);
                        float h01 = SampleAlignedBorderHeight(sx0, sz1);
                        float h11 = SampleAlignedBorderHeight(sx1, sz1);

                        float h0 = h00 + (h10 - h00) * tx;
                        float h1 = h01 + (h11 - h01) * tx;
                        y = h0 + (h1 - h0) * tz;
                    }

                    int idx = rowOffset + gx;
                    gridHeights[idx] = y;
                    positions[idx] = new Vector3(worldX, y, worldZ);
                    uvs[idx] = new Vector2(u, v);
                }
            }

            int cellsX = gridW - 1;
            int cellsZ = gridH - 1;

            int maxPatchLod = BitOperationsLog2Floor(Math.Max(1, Math.Min(regionCellsX, regionCellsZ)));
            int leftRatio = useLod ? ComputeEdgeRatio(effectiveLodLevel, Math.Min(lodSpec.LeftNeighborLod, maxPatchLod)) : 1;
            int rightRatio = useLod ? ComputeEdgeRatio(effectiveLodLevel, Math.Min(lodSpec.RightNeighborLod, maxPatchLod)) : 1;
            int bottomRatio = useLod ? ComputeEdgeRatio(effectiveLodLevel, Math.Min(lodSpec.BottomNeighborLod, maxPatchLod)) : 1;
            int topRatio = useLod ? ComputeEdgeRatio(effectiveLodLevel, Math.Min(lodSpec.TopNeighborLod, maxPatchLod)) : 1;

            if (bottomRatio > 1)
            {
                SnapBorderEdgeHeights(gridHeights, positions, gridW, cellsX, bottomRatio, isHorizontal: true, fixedCoord: 0);
            }
            if (topRatio > 1)
            {
                SnapBorderEdgeHeights(gridHeights, positions, gridW, cellsX, topRatio, isHorizontal: true, fixedCoord: cellsZ);
            }
            if (leftRatio > 1)
            {
                SnapBorderEdgeHeights(gridHeights, positions, gridW, cellsZ, leftRatio, isHorizontal: false, fixedCoord: 0);
            }
            if (rightRatio > 1)
            {
                SnapBorderEdgeHeights(gridHeights, positions, gridW, cellsZ, rightRatio, isHorizontal: false, fixedCoord: cellsX);
            }

            for (int gz = 0; gz < gridH; gz++)
            {
                int zPrev = Math.Max(0, gz - 1);
                int zNext = Math.Min(gridH - 1, gz + 1);
                float dz = (zNext - zPrev) * cellSizeZ;
                float invDz = dz > 1e-6f ? 1f / dz : 0f;

                int rowOffset = gz * gridW;
                int rowPrev = zPrev * gridW;
                int rowNext = zNext * gridW;

                for (int gx = 0; gx < gridW; gx++)
                {
                    int xPrev = Math.Max(0, gx - 1);
                    int xNext = Math.Min(gridW - 1, gx + 1);
                    float dx = (xNext - xPrev) * cellSizeX;
                    float invDx = dx > 1e-6f ? 1f / dx : 0f;

                    float dhdx = (gridHeights[rowOffset + xNext] - gridHeights[rowOffset + xPrev]) * invDx;
                    float dhdz = (gridHeights[rowNext + gx] - gridHeights[rowPrev + gx]) * invDz;

                    bool onEdge = gx == 0 || gz == 0 || gx == gridW - 1 || gz == gridH - 1;
                    if (onEdge && (patch.HasValue || neighbors != null) && (exactResolution || steppedResolution))
                    {
                        int x = steppedResolution ? srcXCoords![gx] : region.X + gx;
                        int z = steppedResolution ? srcZCoords![gz] : region.Z + gz;
                        float hLeft = SampleCrossTileOrSelf(x - 1, z, isXAxis: true, out float distLeftX);
                        float hRight = SampleCrossTileOrSelf(x + 1, z, isXAxis: true, out float distRightX);
                        float hBack = SampleCrossTileOrSelf(x, z - 1, isXAxis: false, out float distBackZ);
                        float hFront = SampleCrossTileOrSelf(x, z + 1, isXAxis: false, out float distFrontZ);
                        float spanX = distLeftX + distRightX;
                        float spanZ = distBackZ + distFrontZ;
                        if (spanX > 1e-6f) dhdx = (hRight - hLeft) / spanX;
                        if (spanZ > 1e-6f) dhdz = (hFront - hBack) / spanZ;
                    }

                    float nx = -dhdx;
                    float ny = 1f;
                    float nz = -dhdz;
                    float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (len > 1e-6f)
                    {
                        float invLen = 1f / len;
                        normals[rowOffset + gx] = new Vector3(nx * invLen, ny * invLen, nz * invLen);
                    }
                    else
                    {
                        normals[rowOffset + gx] = new Vector3(0f, 1f, 0f);
                    }
                }
            }

            int holeW = srcW - 1;
            int holeH = srcH - 1;
            var holes = hm.m_Holes;
            bool hasHoles = holes != null && holeW > 0 && holeH > 0 && holes.Length >= holeW * holeH;

            bool IsGridCellHole(int cx, int cz)
            {
                if (!hasHoles) return false;
                if (steppedResolution)
                {
                    int hx0 = Math.Min(srcXCoords![cx], holeW - 1);
                    int hx1 = Math.Clamp(srcXCoords[cx + 1], hx0 + 1, holeW);
                    int hz0 = Math.Min(srcZCoords![cz], holeH - 1);
                    int hz1 = Math.Clamp(srcZCoords[cz + 1], hz0 + 1, holeH);
                    for (int hz = hz0; hz < hz1; hz++)
                    {
                        int hRow = hz * holeW;
                        for (int hx = hx0; hx < hx1; hx++)
                        {
                            if (holes![hRow + hx] != 0)
                            {
                                return false;
                            }
                        }
                    }
                    return true;
                }

                int sampleZ = region.Z + Math.Min((int)(((cz + 0.5f) / cellsZ) * regionCellsZ), regionCellsZ - 1);
                int sampleX = region.X + Math.Min((int)(((cx + 0.5f) / cellsX) * regionCellsX), regionCellsX - 1);
                return holes![sampleZ * holeW + sampleX] == 0;
            }

            var indicesList = new List<int>(cellsX * cellsZ * 6);
            int skippedHoles = 0;

            bool stitchBottom = bottomRatio > 1 && cellsZ >= 2 && cellsX >= bottomRatio;
            bool stitchTop = topRatio > 1 && cellsZ >= 2 && cellsX >= topRatio;
            bool stitchLeft = leftRatio > 1 && cellsX >= 2 && cellsZ >= leftRatio;
            bool stitchRight = rightRatio > 1 && cellsX >= 2 && cellsZ >= rightRatio;

            int cxStart = stitchLeft ? 1 : 0;
            int cxEnd = stitchRight ? cellsX - 1 : cellsX;
            int czStart = stitchBottom ? 1 : 0;
            int czEnd = stitchTop ? cellsZ - 1 : cellsZ;

            for (int cz = czStart; cz < czEnd; cz++)
            {
                int row0 = cz * gridW;
                int row1 = (cz + 1) * gridW;

                for (int cx = cxStart; cx < cxEnd; cx++)
                {
                    if (IsGridCellHole(cx, cz))
                    {
                        skippedHoles++;
                        continue;
                    }

                    int i00 = row0 + cx;
                    int i10 = row0 + cx + 1;
                    int i01 = row1 + cx;
                    int i11 = row1 + cx + 1;

                    // Unity left-handed CW winding facing +Y along diagonal 00-11.
                    indicesList.Add(i00);
                    indicesList.Add(i01);
                    indicesList.Add(i11);

                    indicesList.Add(i00);
                    indicesList.Add(i11);
                    indicesList.Add(i10);
                }
            }

            if (stitchBottom)
            {
                EmitStitchedHorizontalEdge(indicesList, gridW, cellsX, borderRow: 0, innerRow: 1, ratio: bottomRatio, isBottom: true, skipLeftCorner: stitchLeft, skipRightCorner: stitchRight, IsGridCellHole, ref skippedHoles);
            }
            if (stitchTop)
            {
                EmitStitchedHorizontalEdge(indicesList, gridW, cellsX, borderRow: cellsZ, innerRow: cellsZ - 1, ratio: topRatio, isBottom: false, skipLeftCorner: stitchLeft, skipRightCorner: stitchRight, IsGridCellHole, ref skippedHoles);
            }
            if (stitchLeft)
            {
                EmitStitchedVerticalEdge(indicesList, gridW, cellsZ, borderCol: 0, innerCol: 1, ratio: leftRatio, isLeft: true, skipBottomCorner: stitchBottom, skipTopCorner: stitchTop, IsGridCellHole, ref skippedHoles);
            }
            if (stitchRight)
            {
                EmitStitchedVerticalEdge(indicesList, gridW, cellsZ, borderCol: cellsX, innerCol: cellsX - 1, ratio: rightRatio, isLeft: false, skipBottomCorner: stitchBottom, skipTopCorner: stitchTop, IsGridCellHole, ref skippedHoles);
            }

            List<Vector3>? skirtPosList = null;
            List<Vector3>? skirtNormList = null;
            List<Vector2>? skirtUvList = null;
            if (useLod && lodSpec.AddTransitionSkirts && lodSpec.SkirtDepth > 0f && float.IsFinite(lodSpec.SkirtDepth))
            {
                float depth = lodSpec.SkirtDepth;
                if (bottomRatio > 1 || (lodSpec.BottomNeighborLod >= 0 && lodSpec.BottomNeighborLod != effectiveLodLevel))
                    AppendEdgeSkirt(ref skirtPosList, ref skirtNormList, ref skirtUvList, positions, normals, uvs, indicesList, gridW, cellsX, isHorizontal: true, fixedCoord: 0, cellPerp: 0, reverse: false, depth, IsGridCellHole);
                if (topRatio > 1 || (lodSpec.TopNeighborLod >= 0 && lodSpec.TopNeighborLod != effectiveLodLevel))
                    AppendEdgeSkirt(ref skirtPosList, ref skirtNormList, ref skirtUvList, positions, normals, uvs, indicesList, gridW, cellsX, isHorizontal: true, fixedCoord: cellsZ, cellPerp: cellsZ - 1, reverse: true, depth, IsGridCellHole);
                if (leftRatio > 1 || (lodSpec.LeftNeighborLod >= 0 && lodSpec.LeftNeighborLod != effectiveLodLevel))
                    AppendEdgeSkirt(ref skirtPosList, ref skirtNormList, ref skirtUvList, positions, normals, uvs, indicesList, gridW, cellsZ, isHorizontal: false, fixedCoord: 0, cellPerp: 0, reverse: true, depth, IsGridCellHole);
                if (rightRatio > 1 || (lodSpec.RightNeighborLod >= 0 && lodSpec.RightNeighborLod != effectiveLodLevel))
                    AppendEdgeSkirt(ref skirtPosList, ref skirtNormList, ref skirtUvList, positions, normals, uvs, indicesList, gridW, cellsZ, isHorizontal: false, fixedCoord: cellsX, cellPerp: cellsX - 1, reverse: false, depth, IsGridCellHole);

                if (skirtPosList != null)
                {
                    int origLen = positions.Length;
                    Array.Resize(ref positions, origLen + skirtPosList.Count);
                    Array.Resize(ref normals, origLen + skirtNormList!.Count);
                    Array.Resize(ref uvs, origLen + skirtUvList!.Count);
                    skirtPosList.CopyTo(positions, origLen);
                    skirtNormList.CopyTo(normals, origLen);
                    skirtUvList.CopyTo(uvs, origLen);
                }
            }

            byte[]? bakedAlbedoBytes = null;
            int bakedW = 0;
            int bakedH = 0;
            byte[]? bakedNormalBytes = null;
            int bakedNormalW = 0;
            int bakedNormalH = 0;
            byte[]? bakedMaskBytes = null;
            int bakedMaskW = 0;
            int bakedMaskH = 0;
            float avgMetallic = 0f;
            float avgSmoothness = 0f;
            bool hasCustomPbr = false;
            int compositedLayers = 0;
            int normalLayerCount = 0;
            int maskLayerCount = 0;

            if (opts.CompositeSplatmap)
            {
                int maxBakedTexSize = opts.MaxBakedTextureSize <= 0 ? int.MaxValue : Math.Max(2, opts.MaxBakedTextureSize);
                TryCompositeSplatmapChannels(
                    data,
                    maxBakedTexSize,
                    opts.ImageFormat,
                    opts.CompositeNormalMap,
                    opts.CompositeMaskMap,
                    textureResolver,
                    layerResolver,
                    out bakedAlbedoBytes,
                    out bakedW,
                    out bakedH,
                    out bakedNormalBytes,
                    out bakedNormalW,
                    out bakedNormalH,
                    out bakedMaskBytes,
                    out bakedMaskW,
                    out bakedMaskH,
                    out avgMetallic,
                    out avgSmoothness,
                    out hasCustomPbr,
                    out compositedLayers,
                    out normalLayerCount,
                    out maskLayerCount);
            }

            Vector4[]? tangents = null;
            if (opts.GenerateTangents && bakedNormalBytes is { Length: > 0 })
            {
                tangents = ComputeAnalyticalTangents(normals);
            }

            return new TerrainMeshData
            {
                Positions = positions,
                Normals = normals,
                Tangents = tangents,
                UVs = uvs,
                Indices = indicesList.ToArray(),
                GridWidth = gridW,
                GridHeight = gridH,
                SourceWidth = srcW,
                SourceHeight = srcH,
                TerrainSize = terrainSize,
                SkippedHoleCellCount = skippedHoles,
                BakedAlbedoBytes = bakedAlbedoBytes,
                BakedAlbedoWidth = bakedW,
                BakedAlbedoHeight = bakedH,
                BakedNormalBytes = bakedNormalBytes,
                BakedNormalWidth = bakedNormalW,
                BakedNormalHeight = bakedNormalH,
                BakedMaskMapBytes = bakedMaskBytes,
                BakedMaskMapWidth = bakedMaskW,
                BakedMaskMapHeight = bakedMaskH,
                AverageMetallic = avgMetallic,
                AverageSmoothness = avgSmoothness,
                HasCustomPbrScalars = hasCustomPbr,
                CompositedLayerCount = compositedLayers,
                NormalLayerCount = normalLayerCount,
                MaskLayerCount = maskLayerCount
            };

            float SampleSelf(int x, int z) => Math.Max((short)0, rawHeights[z * srcW + x]) * invDenomTimesScaleY;

            float SampleAlignedBorderHeight(int x, int z)
            {
                float selfY = SampleSelf(x, z);
                if (!alignBorders || neighbors == null) return selfY;

                double sum = selfY;
                int count = 1;
                float uNorm = srcW > 1 ? x / (float)(srcW - 1) : 0f;
                float vNorm = srcH > 1 ? z / (float)(srcH - 1) : 0f;
                if (x == 0 && neighbors.Left is { HasValidHeightmap: true } leftHm)
                {
                    sum += SampleNeighborEdgeY(leftHm, leftUnit, neighbors.LeftOffsetY, 1f, vNorm);
                    count++;
                }
                else if (x == srcW - 1 && neighbors.Right is { HasValidHeightmap: true } rightHm)
                {
                    sum += SampleNeighborEdgeY(rightHm, rightUnit, neighbors.RightOffsetY, 0f, vNorm);
                    count++;
                }
                if (z == 0 && neighbors.Bottom is { HasValidHeightmap: true } bottomHm)
                {
                    sum += SampleNeighborEdgeY(bottomHm, bottomUnit, neighbors.BottomOffsetY, uNorm, 1f);
                    count++;
                }
                else if (z == srcH - 1 && neighbors.Top is { HasValidHeightmap: true } topHm)
                {
                    sum += SampleNeighborEdgeY(topHm, topUnit, neighbors.TopOffsetY, uNorm, 0f);
                    count++;
                }
                if (x == 0 && z == 0 && neighbors.BottomLeft is { HasValidHeightmap: true } blHm)
                {
                    sum += SampleNeighborEdgeY(blHm, bottomLeftUnit, neighbors.BottomLeftOffsetY, 1f, 1f);
                    count++;
                }
                else if (x == srcW - 1 && z == 0 && neighbors.BottomRight is { HasValidHeightmap: true } brHm)
                {
                    sum += SampleNeighborEdgeY(brHm, bottomRightUnit, neighbors.BottomRightOffsetY, 0f, 1f);
                    count++;
                }
                else if (x == 0 && z == srcH - 1 && neighbors.TopLeft is { HasValidHeightmap: true } tlHm)
                {
                    sum += SampleNeighborEdgeY(tlHm, topLeftUnit, neighbors.TopLeftOffsetY, 1f, 0f);
                    count++;
                }
                else if (x == srcW - 1 && z == srcH - 1 && neighbors.TopRight is { HasValidHeightmap: true } trHm)
                {
                    sum += SampleNeighborEdgeY(trHm, topRightUnit, neighbors.TopRightOffsetY, 0f, 0f);
                    count++;
                }
                return (float)(sum / count);
            }

            float SampleCrossTileOrSelf(int x, int z, bool isXAxis, out float distance)
            {
                if (x < 0)
                {
                    if (neighbors?.Left is { HasValidHeightmap: true } leftHm)
                    {
                        float vNorm = srcH > 1 ? Math.Clamp(z, 0, srcH - 1) / (float)(srcH - 1) : 0f;
                        distance = leftHm.m_Scale.X;
                        double sum = SampleNeighborInteriorY(leftHm, leftUnit, neighbors.LeftOffsetY, leftHm.EffectiveWidth - 2, vNorm, horizontalEdge: false);
                        int count = 1;
                        if (alignBorders && z == 0 && neighbors.BottomLeft is { HasValidHeightmap: true } blHm)
                        {
                            sum += SampleNeighborInteriorY(blHm, bottomLeftUnit, neighbors.BottomLeftOffsetY, blHm.EffectiveWidth - 2, 1f, horizontalEdge: false);
                            count++;
                        }
                        else if (alignBorders && z == srcH - 1 && neighbors.TopLeft is { HasValidHeightmap: true } tlHm)
                        {
                            sum += SampleNeighborInteriorY(tlHm, topLeftUnit, neighbors.TopLeftOffsetY, tlHm.EffectiveWidth - 2, 0f, horizontalEdge: false);
                            count++;
                        }
                        return (float)(sum / count);
                    }
                    distance = 0f;
                    return SampleAlignedBorderHeight(0, Math.Clamp(z, 0, srcH - 1));
                }
                if (x >= srcW)
                {
                    if (neighbors?.Right is { HasValidHeightmap: true } rightHm)
                    {
                        float vNorm = srcH > 1 ? Math.Clamp(z, 0, srcH - 1) / (float)(srcH - 1) : 0f;
                        distance = rightHm.m_Scale.X;
                        double sum = SampleNeighborInteriorY(rightHm, rightUnit, neighbors.RightOffsetY, 1, vNorm, horizontalEdge: false);
                        int count = 1;
                        if (alignBorders && z == 0 && neighbors.BottomRight is { HasValidHeightmap: true } brHm)
                        {
                            sum += SampleNeighborInteriorY(brHm, bottomRightUnit, neighbors.BottomRightOffsetY, 1, 1f, horizontalEdge: false);
                            count++;
                        }
                        else if (alignBorders && z == srcH - 1 && neighbors.TopRight is { HasValidHeightmap: true } trHm)
                        {
                            sum += SampleNeighborInteriorY(trHm, topRightUnit, neighbors.TopRightOffsetY, 1, 0f, horizontalEdge: false);
                            count++;
                        }
                        return (float)(sum / count);
                    }
                    distance = 0f;
                    return SampleAlignedBorderHeight(srcW - 1, Math.Clamp(z, 0, srcH - 1));
                }
                if (z < 0)
                {
                    if (neighbors?.Bottom is { HasValidHeightmap: true } bottomHm)
                    {
                        float uNorm = srcW > 1 ? Math.Clamp(x, 0, srcW - 1) / (float)(srcW - 1) : 0f;
                        distance = bottomHm.m_Scale.Z;
                        double sum = SampleNeighborInteriorY(bottomHm, bottomUnit, neighbors.BottomOffsetY, bottomHm.EffectiveHeight - 2, uNorm, horizontalEdge: true);
                        int count = 1;
                        if (alignBorders && x == 0 && neighbors.BottomLeft is { HasValidHeightmap: true } blHm)
                        {
                            sum += SampleNeighborInteriorY(blHm, bottomLeftUnit, neighbors.BottomLeftOffsetY, blHm.EffectiveHeight - 2, 1f, horizontalEdge: true);
                            count++;
                        }
                        else if (alignBorders && x == srcW - 1 && neighbors.BottomRight is { HasValidHeightmap: true } brHm)
                        {
                            sum += SampleNeighborInteriorY(brHm, bottomRightUnit, neighbors.BottomRightOffsetY, brHm.EffectiveHeight - 2, 0f, horizontalEdge: true);
                            count++;
                        }
                        return (float)(sum / count);
                    }
                    distance = 0f;
                    return SampleAlignedBorderHeight(Math.Clamp(x, 0, srcW - 1), 0);
                }
                if (z >= srcH)
                {
                    if (neighbors?.Top is { HasValidHeightmap: true } topHm)
                    {
                        float uNorm = srcW > 1 ? Math.Clamp(x, 0, srcW - 1) / (float)(srcW - 1) : 0f;
                        distance = topHm.m_Scale.Z;
                        double sum = SampleNeighborInteriorY(topHm, topUnit, neighbors.TopOffsetY, 1, uNorm, horizontalEdge: true);
                        int count = 1;
                        if (alignBorders && x == 0 && neighbors.TopLeft is { HasValidHeightmap: true } tlHm)
                        {
                            sum += SampleNeighborInteriorY(tlHm, topLeftUnit, neighbors.TopLeftOffsetY, 1, 1f, horizontalEdge: true);
                            count++;
                        }
                        else if (alignBorders && x == srcW - 1 && neighbors.TopRight is { HasValidHeightmap: true } trHm)
                        {
                            sum += SampleNeighborInteriorY(trHm, topRightUnit, neighbors.TopRightOffsetY, 1, 0f, horizontalEdge: true);
                            count++;
                        }
                        return (float)(sum / count);
                    }
                    distance = 0f;
                    return SampleAlignedBorderHeight(Math.Clamp(x, 0, srcW - 1), srcH - 1);
                }

                distance = isXAxis ? scale.X : scale.Z;
                return SampleAlignedBorderHeight(x, z);
            }
        }

        private static int BitOperationsLog2Floor(int value)
        {
            int level = 0;
            while (value >= 2)
            {
                value >>= 1;
                level++;
            }
            return level;
        }

        private static int ComputeEdgeRatio(int selfLod, int neighborLod)
        {
            if (neighborLod <= selfLod) return 1;
            int diff = neighborLod - selfLod;
            return diff >= 30 ? 1 << 30 : (1 << diff);
        }

        private static float SampleNeighborEdgeY(TerrainHeightmap neighbor, float unit, float offsetY, float uNorm, float vNorm)
        {
            int nw = neighbor.EffectiveWidth;
            int nh = neighbor.EffectiveHeight;
            float fx = Math.Clamp(uNorm, 0f, 1f) * (nw - 1);
            float fz = Math.Clamp(vNorm, 0f, 1f) * (nh - 1);
            int x0 = (int)fx;
            int x1 = Math.Min(nw - 1, x0 + 1);
            int z0 = (int)fz;
            int z1 = Math.Min(nh - 1, z0 + 1);
            float tx = fx - x0;
            float tz = fz - z0;
            var h = neighbor.m_Heights;
            float h00 = Math.Max((short)0, h[z0 * nw + x0]) * unit;
            float h10 = Math.Max((short)0, h[z0 * nw + x1]) * unit;
            float h01 = Math.Max((short)0, h[z1 * nw + x0]) * unit;
            float h11 = Math.Max((short)0, h[z1 * nw + x1]) * unit;
            float a = h00 + (h10 - h00) * tx;
            float b = h01 + (h11 - h01) * tx;
            return a + (b - a) * tz + offsetY;
        }

        private static float SampleNeighborInteriorY(TerrainHeightmap neighbor, float unit, float offsetY, int fixedIndex, float alongNorm, bool horizontalEdge)
        {
            int nw = neighbor.EffectiveWidth;
            int nh = neighbor.EffectiveHeight;
            if (horizontalEdge)
            {
                int iz = Math.Clamp(fixedIndex, 0, nh - 1);
                float fx = Math.Clamp(alongNorm, 0f, 1f) * (nw - 1);
                int x0 = (int)fx;
                int x1 = Math.Min(nw - 1, x0 + 1);
                float tx = fx - x0;
                var h = neighbor.m_Heights;
                float h0 = Math.Max((short)0, h[iz * nw + x0]) * unit;
                float h1 = Math.Max((short)0, h[iz * nw + x1]) * unit;
                return h0 + (h1 - h0) * tx + offsetY;
            }
            else
            {
                int ix = Math.Clamp(fixedIndex, 0, nw - 1);
                float fz = Math.Clamp(alongNorm, 0f, 1f) * (nh - 1);
                int z0 = (int)fz;
                int z1 = Math.Min(nh - 1, z0 + 1);
                float tz = fz - z0;
                var h = neighbor.m_Heights;
                float h0 = Math.Max((short)0, h[z0 * nw + ix]) * unit;
                float h1 = Math.Max((short)0, h[z1 * nw + ix]) * unit;
                return h0 + (h1 - h0) * tz + offsetY;
            }
        }

        private static void SnapBorderEdgeHeights(
            float[] gridHeights,
            Vector3[] positions,
            int gridW,
            int cellsAlongEdge,
            int ratio,
            bool isHorizontal,
            int fixedCoord)
        {
            for (int start = 0; start < cellsAlongEdge; start += ratio)
            {
                int end = Math.Min(cellsAlongEdge, start + ratio);
                if (end - start <= 1) continue;

                int idx0 = isHorizontal ? fixedCoord * gridW + start : start * gridW + fixedCoord;
                int idx1 = isHorizontal ? fixedCoord * gridW + end : end * gridW + fixedCoord;
                float y0 = gridHeights[idx0];
                float y1 = gridHeights[idx1];
                float invSpan = 1f / (end - start);
                for (int k = start + 1; k < end; k++)
                {
                    int idx = isHorizontal ? fixedCoord * gridW + k : k * gridW + fixedCoord;
                    float y = y0 + (y1 - y0) * ((k - start) * invSpan);
                    gridHeights[idx] = y;
                    var p = positions[idx];
                    positions[idx] = new Vector3(p.X, y, p.Z);
                }
            }
        }

        private static void EmitStitchedHorizontalEdge(
            List<int> indices,
            int gridW,
            int cellsX,
            int borderRow,
            int innerRow,
            int ratio,
            bool isBottom,
            bool skipLeftCorner,
            bool skipRightCorner,
            Func<int, int, bool> isHole,
            ref int skippedHoles)
        {
            int cellZ = isBottom ? 0 : innerRow;
            int borderBase = borderRow * gridW;
            int innerBase = innerRow * gridW;

            for (int a0 = 0; a0 < cellsX; a0 += ratio)
            {
                int a1 = Math.Min(cellsX, a0 + ratio);
                bool hasHole = false;
                for (int cx = a0; cx < a1; cx++)
                {
                    if (isHole(cx, cellZ)) { hasHole = true; break; }
                }

                if (hasHole || a1 - a0 <= 1)
                {
                    for (int cx = a0; cx < a1; cx++)
                    {
                        if (isHole(cx, cellZ)) { skippedHoles++; continue; }
                        int i00 = isBottom ? borderBase + cx : innerBase + cx;
                        int i10 = isBottom ? borderBase + cx + 1 : innerBase + cx + 1;
                        int i01 = isBottom ? innerBase + cx : borderBase + cx;
                        int i11 = isBottom ? innerBase + cx + 1 : borderBase + cx + 1;
                        if (skipLeftCorner && cx == 0)
                        {
                            if (isBottom) { indices.Add(i00); indices.Add(i11); indices.Add(i10); }
                            else { indices.Add(i01); indices.Add(i11); indices.Add(i10); }
                            continue;
                        }
                        if (skipRightCorner && cx == cellsX - 1)
                        {
                            if (isBottom) { indices.Add(i00); indices.Add(i01); indices.Add(i10); }
                            else { indices.Add(i00); indices.Add(i01); indices.Add(i11); }
                            continue;
                        }
                        indices.Add(i00); indices.Add(i01); indices.Add(i11);
                        indices.Add(i00); indices.Add(i11); indices.Add(i10);
                    }
                    continue;
                }

                int innerStart = skipLeftCorner && a0 == 0 ? 1 : a0;
                int innerEnd = skipRightCorner && a1 == cellsX ? cellsX - 1 : a1;
                if (innerStart > innerEnd) innerStart = innerEnd = (a0 + a1) / 2;
                int mid = Math.Clamp((a0 + a1) / 2, innerStart, innerEnd);
                int iA0 = borderBase + a0;
                int iA1 = borderBase + a1;

                if (isBottom)
                {
                    for (int x = innerStart; x < mid; x++)
                    {
                        indices.Add(iA0);
                        indices.Add(innerBase + x);
                        indices.Add(innerBase + x + 1);
                    }
                    indices.Add(iA0);
                    indices.Add(innerBase + mid);
                    indices.Add(iA1);
                    for (int x = mid; x < innerEnd; x++)
                    {
                        indices.Add(iA1);
                        indices.Add(innerBase + x);
                        indices.Add(innerBase + x + 1);
                    }
                }
                else
                {
                    for (int x = innerStart; x < mid; x++)
                    {
                        indices.Add(iA0);
                        indices.Add(innerBase + x + 1);
                        indices.Add(innerBase + x);
                    }
                    indices.Add(iA0);
                    indices.Add(iA1);
                    indices.Add(innerBase + mid);
                    for (int x = mid; x < innerEnd; x++)
                    {
                        indices.Add(iA1);
                        indices.Add(innerBase + x + 1);
                        indices.Add(innerBase + x);
                    }
                }
            }
        }

        private static void EmitStitchedVerticalEdge(
            List<int> indices,
            int gridW,
            int cellsZ,
            int borderCol,
            int innerCol,
            int ratio,
            bool isLeft,
            bool skipBottomCorner,
            bool skipTopCorner,
            Func<int, int, bool> isHole,
            ref int skippedHoles)
        {
            int cellX = isLeft ? 0 : innerCol;
            for (int a0 = 0; a0 < cellsZ; a0 += ratio)
            {
                int a1 = Math.Min(cellsZ, a0 + ratio);
                bool hasHole = false;
                for (int cz = a0; cz < a1; cz++)
                {
                    if (isHole(cellX, cz)) { hasHole = true; break; }
                }

                if (hasHole || a1 - a0 <= 1)
                {
                    for (int cz = a0; cz < a1; cz++)
                    {
                        if (isHole(cellX, cz)) { skippedHoles++; continue; }
                        int row0 = cz * gridW;
                        int row1 = (cz + 1) * gridW;
                        int i00 = row0 + cellX;
                        int i10 = row0 + cellX + 1;
                        int i01 = row1 + cellX;
                        int i11 = row1 + cellX + 1;
                        if (skipBottomCorner && cz == 0)
                        {
                            if (isLeft) { indices.Add(i00); indices.Add(i01); indices.Add(i11); }
                            else { indices.Add(i10); indices.Add(i01); indices.Add(i11); }
                            continue;
                        }
                        if (skipTopCorner && cz == cellsZ - 1)
                        {
                            if (isLeft) { indices.Add(i00); indices.Add(i01); indices.Add(i10); }
                            else { indices.Add(i00); indices.Add(i11); indices.Add(i10); }
                            continue;
                        }
                        indices.Add(i00); indices.Add(i01); indices.Add(i11);
                        indices.Add(i00); indices.Add(i11); indices.Add(i10);
                    }
                    continue;
                }

                int innerStart = skipBottomCorner && a0 == 0 ? 1 : a0;
                int innerEnd = skipTopCorner && a1 == cellsZ ? cellsZ - 1 : a1;
                if (innerStart > innerEnd) innerStart = innerEnd = (a0 + a1) / 2;
                int mid = Math.Clamp((a0 + a1) / 2, innerStart, innerEnd);
                int iA0 = a0 * gridW + borderCol;
                int iA1 = a1 * gridW + borderCol;

                if (isLeft)
                {
                    for (int z = innerStart; z < mid; z++)
                    {
                        indices.Add(iA0);
                        indices.Add((z + 1) * gridW + innerCol);
                        indices.Add(z * gridW + innerCol);
                    }
                    indices.Add(iA0);
                    indices.Add(iA1);
                    indices.Add(mid * gridW + innerCol);
                    for (int z = mid; z < innerEnd; z++)
                    {
                        indices.Add(iA1);
                        indices.Add((z + 1) * gridW + innerCol);
                        indices.Add(z * gridW + innerCol);
                    }
                }
                else
                {
                    for (int z = innerStart; z < mid; z++)
                    {
                        indices.Add(iA0);
                        indices.Add(z * gridW + innerCol);
                        indices.Add((z + 1) * gridW + innerCol);
                    }
                    indices.Add(iA0);
                    indices.Add(mid * gridW + innerCol);
                    indices.Add(iA1);
                    for (int z = mid; z < innerEnd; z++)
                    {
                        indices.Add(iA1);
                        indices.Add(z * gridW + innerCol);
                        indices.Add((z + 1) * gridW + innerCol);
                    }
                }
            }
        }

        private static void AppendEdgeSkirt(
            ref List<Vector3>? skirtPositions,
            ref List<Vector3>? skirtNormals,
            ref List<Vector2>? skirtUvs,
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            List<int> indices,
            int gridW,
            int cellsAlongEdge,
            bool isHorizontal,
            int fixedCoord,
            int cellPerp,
            bool reverse,
            float depth,
            Func<int, int, bool> isHole)
        {
            skirtPositions ??= new List<Vector3>(cellsAlongEdge + 1);
            skirtNormals ??= new List<Vector3>(cellsAlongEdge + 1);
            skirtUvs ??= new List<Vector2>(cellsAlongEdge + 1);

            int baseIdx = positions.Length + skirtPositions.Count;
            for (int k = 0; k <= cellsAlongEdge; k++)
            {
                int srcIdx = isHorizontal ? fixedCoord * gridW + k : k * gridW + fixedCoord;
                var p = positions[srcIdx];
                skirtPositions.Add(new Vector3(p.X, p.Y - depth, p.Z));
                skirtNormals.Add(normals[srcIdx]);
                skirtUvs.Add(uvs[srcIdx]);
            }

            for (int k = 0; k < cellsAlongEdge; k++)
            {
                int cx = isHorizontal ? k : cellPerp;
                int cz = isHorizontal ? cellPerp : k;
                if (isHole(cx, cz))
                {
                    continue;
                }
                int top0 = isHorizontal ? fixedCoord * gridW + k : k * gridW + fixedCoord;
                int top1 = isHorizontal ? fixedCoord * gridW + k + 1 : (k + 1) * gridW + fixedCoord;
                int bot0 = baseIdx + k;
                int bot1 = baseIdx + k + 1;
                if (!reverse)
                {
                    indices.Add(top0); indices.Add(top1); indices.Add(bot1);
                    indices.Add(top0); indices.Add(bot1); indices.Add(bot0);
                }
                else
                {
                    indices.Add(top0); indices.Add(bot1); indices.Add(top1);
                    indices.Add(top0); indices.Add(bot0); indices.Add(bot1);
                }
            }
        }

        public static float HeightUnit(TerrainHeightmap map) => map.m_Scale.Y /
            (map.m_Heights.AsSpan(0, checked(map.EffectiveWidth * map.EffectiveHeight)).Contains(short.MaxValue) ? 32767f : 32766f);

        /// <summary>
        /// Converts a Unity <see cref="Terrain"/> and its <see cref="TerrainData"/> into
        /// <see cref="ImportedMesh"/>, <see cref="ImportedMaterial"/>, and optional baked
        /// <see cref="ImportedTexture"/> following <see cref="ModelConverter"/>'s exact right-handed
        /// X-mirrored coordinate &amp; winding convention for <see cref="GltfExporter"/>.
        /// </summary>
        public static TerrainConversionResult? ConvertToImported(
            Terrain? terrain,
            TerrainData data,
            ImportedFrame? targetFrame,
            string? baseName = null,
            TerrainConversionOptions? options = null,
            Func<PPtr<Texture2D>, Texture2D?>? textureResolver = null,
            Func<PPtr<TerrainLayer>, TerrainLayer?>? layerResolver = null)
        {
            var opts = options ?? new TerrainConversionOptions();
            var meshData = BuildTerrainMeshData(data, opts, textureResolver, layerResolver);
            if (meshData == null || meshData.Positions.Length == 0 || meshData.Indices.Length < 3)
            {
                return null;
            }

            var safeBaseName = !string.IsNullOrWhiteSpace(baseName)
                ? baseName.Trim()
                : (!string.IsNullOrWhiteSpace(data.m_Name) ? data.m_Name.Trim() : $"Terrain_{data.m_PathID}");
            var meshName = $"{safeBaseName}_TerrainMesh";
            var materialName = $"{safeBaseName}_TerrainMat";
            var ext = opts.ImageFormat.GetFileExtension();
            var textureName = $"{safeBaseName}_TerrainAlbedo{ext}";
            var normalTextureName = $"{safeBaseName}_TerrainNormal{ext}";
            var maskTextureName = $"{safeBaseName}_TerrainMaskMap{ext}";

            bool hasTangents = meshData.Tangents != null && meshData.Tangents.Length == meshData.Positions.Length;
            var vertices = new List<ImportedVertex>(meshData.Positions.Length);
            for (int i = 0; i < meshData.Positions.Length; i++)
            {
                var p = meshData.Positions[i];
                var n = meshData.Normals[i];
                var uv = meshData.UVs[i];
                var uvChannels = new float[8][];
                uvChannels[0] = new[] { uv.X, uv.Y };

                var vertex = new ImportedVertex
                {
                    // Mirror X to match ModelConverter right-handed space.
                    Vertex = new Vector3(-p.X, p.Y, p.Z),
                    Normal = new Vector3(-n.X, n.Y, n.Z),
                    UV = uvChannels
                };
                if (hasTangents)
                {
                    var tan = meshData.Tangents![i];
                    // Mirror X and flip tangent handedness W (-1 LH -> +1 RH) to match ModelConverter.
                    vertex.Tangent = new Vector4(-tan.X, tan.Y, tan.Z, -tan.W);
                }
                vertices.Add(vertex);
            }

            int triCount = meshData.Indices.Length / 3;
            var faces = new List<ImportedFace>(triCount);
            for (int t = 0; t < triCount; t++)
            {
                int baseIdx = t * 3;
                // Reverse winding to preserve upward +Y front-facing normals after X-mirror.
                faces.Add(new ImportedFace
                {
                    VertexIndices = new[]
                    {
                        meshData.Indices[baseIdx + 2],
                        meshData.Indices[baseIdx + 1],
                        meshData.Indices[baseIdx]
                    }
                });
            }

            var hasUv = new bool[8];
            hasUv[0] = true;

            var importedMesh = new ImportedMesh
            {
                Path = targetFrame?.Path ?? safeBaseName,
                SourceMeshName = meshName,
                GeometryKey = $"terrain:{data.assetsFile?.fileName ?? string.Empty}:{data.m_PathID}:{meshData.GridWidth}x{meshData.GridHeight}",
                TargetFrame = targetFrame,
                VertexList = vertices,
                SubmeshList = new List<ImportedSubmesh>
                {
                    new ImportedSubmesh
                    {
                        Material = materialName,
                        BaseVertex = 0,
                        FaceList = faces
                    }
                },
                hasNormal = true,
                hasUV = hasUv,
                hasTangent = hasTangents,
                hasColor = false
            };

            ImportedTexture? importedTexture = null;
            ImportedTexture? importedNormalTexture = null;
            ImportedTexture? importedMaskTexture = null;
            float scalarMetallic = meshData.HasCustomPbrScalars ? Math.Clamp(meshData.AverageMetallic, 0f, 1f) : 0f;
            float scalarRoughness = meshData.HasCustomPbrScalars ? Math.Clamp(1f - meshData.AverageSmoothness, 0.04f, 1f) : 0.90f;
            var importedMaterial = new ImportedMaterial
            {
                Name = materialName,
                Diffuse = meshData.BakedAlbedoBytes != null
                    ? new Color(1f, 1f, 1f, 1f)
                    : new Color(0.56f, 0.59f, 0.52f, 1f),
                Ambient = new Color(0.2f, 0.2f, 0.2f, 1f),
                Specular = new Color(0.04f, 0.04f, 0.04f, 1f),
                Emissive = new Color(0f, 0f, 0f, 1f),
                Metallic = scalarMetallic,
                Roughness = scalarRoughness,
                DoubleSided = false,
                UnityShaderMetadata = new ImportedUnityShaderMetadata
                {
                    ShaderName = "Nature/Terrain/Standard",
                    Classification = "Terrain"
                }
            };

            if (meshData.BakedAlbedoBytes is { Length: > 0 })
            {
                importedTexture = new ImportedTexture(meshData.BakedAlbedoBytes, textureName);
                importedMaterial.Textures.Add(new ImportedMaterialTexture
                {
                    Name = textureName,
                    Dest = 0,
                    Offset = Vector2.Zero,
                    Scale = new Vector2(1f, 1f)
                });
                importedMaterial.UnityShaderMetadata.TextureProperties["_MainTex"] = textureName;
            }

            if (meshData.BakedNormalBytes is { Length: > 0 })
            {
                importedNormalTexture = new ImportedTexture(meshData.BakedNormalBytes, normalTextureName);
                importedMaterial.Textures.Add(new ImportedMaterialTexture
                {
                    Name = normalTextureName,
                    Dest = 1,
                    Offset = Vector2.Zero,
                    Scale = new Vector2(1f, 1f)
                });
                importedMaterial.UnityShaderMetadata.TextureProperties["_BumpMap"] = normalTextureName;
                importedMaterial.UnityShaderMetadata.TextureProperties["_NormalMap"] = normalTextureName;
                ScopedAuxiliaryTextureSink.Value?.Add(importedNormalTexture);
            }

            if (meshData.BakedMaskMapBytes is { Length: > 0 })
            {
                importedMaskTexture = new ImportedTexture(meshData.BakedMaskMapBytes, maskTextureName);
                importedMaterial.Textures.Add(new ImportedMaterialTexture
                {
                    Name = maskTextureName,
                    Dest = 3,
                    Offset = Vector2.Zero,
                    Scale = new Vector2(1f, 1f)
                });
                importedMaterial.UnityShaderMetadata.TextureProperties["_MaskMap"] = maskTextureName;
                ScopedAuxiliaryTextureSink.Value?.Add(importedMaskTexture);
            }

            return new TerrainConversionResult
            {
                Mesh = importedMesh,
                Material = importedMaterial,
                Texture = importedTexture,
                NormalTexture = importedNormalTexture,
                MaskTexture = importedMaskTexture,
                MeshData = meshData
            };
        }

        private static Vector4[] ComputeAnalyticalTangents(Vector3[] normals)
        {
            var tangents = new Vector4[normals.Length];
            for (int i = 0; i < normals.Length; i++)
            {
                var n = normals[i];
                // In Unity LH terrain space, N=(0,1,0), T=(1,0,0) (+U), B=(0,0,1) (+V), so cross(N,T)=(0,0,-1)=-B => w = -1.
                float tx = 1f - n.X * n.X;
                float ty = -n.X * n.Y;
                float tz = -n.X * n.Z;
                float len = MathF.Sqrt(tx * tx + ty * ty + tz * tz);
                if (len > 1e-6f)
                {
                    float inv = 1f / len;
                    tangents[i] = new Vector4(tx * inv, ty * inv, tz * inv, -1f);
                }
                else
                {
                    tangents[i] = new Vector4(1f, 0f, 0f, -1f);
                }
            }
            return tangents;
        }

        private static void TryCompositeSplatmapChannels(
            TerrainData data, int maxTextureSize, ImageFormat imageFormat,
            bool compositeNormalMap, bool compositeMaskMap,
            Func<PPtr<Texture2D>, Texture2D?>? textureResolver, Func<PPtr<TerrainLayer>, TerrainLayer?>? layerResolver,
            out byte[]? albedoBytes, out int albedoW, out int albedoH,
            out byte[]? normalBytes, out int normalW, out int normalH,
            out byte[]? maskBytes, out int maskW, out int maskH,
            out float avgMetallic, out float avgSmoothness, out bool hasCustomPbr,
            out int compositedLayerCount, out int normalLayerCount, out int maskLayerCount)
        {
            albedoBytes = normalBytes = maskBytes = null;
            albedoW = albedoH = normalW = normalH = maskW = maskH = 0;
            avgMetallic = avgSmoothness = 0f;
            hasCustomPbr = false;
            compositedLayerCount = normalLayerCount = maskLayerCount = 0;

            var layers = ReadPaintLayers(data, (_, ptr) => layerResolver != null ? layerResolver(ptr) : Resolve(ptr));
            if (!Array.Exists(layers, layer => layer != null)) return;

            var channels = CompositePaintChannels(
                data,
                layers,
                (_, ptr) => textureResolver != null ? textureResolver(ptr) : Resolve(ptr),
                maxTextureSize,
                compositeNormalMap,
                compositeMaskMap);

            using (var bitmap = ImageExtensions.CreateBgraUnpremulBitmap(channels.AlbedoBgra, channels.Width, channels.Height, flipVertical: false))
            using (var encoded = bitmap.ConvertToStream(imageFormat))
            {
                albedoBytes = encoded.ToArray();
            }
            albedoW = channels.Width;
            albedoH = channels.Height;

            if (channels.NormalBgra != null)
            {
                using var normalBmp = ImageExtensions.CreateBgraUnpremulBitmap(channels.NormalBgra, channels.Width, channels.Height, flipVertical: false);
                using var normalEncoded = normalBmp.ConvertToStream(imageFormat);
                normalBytes = normalEncoded.ToArray();
                normalW = channels.Width;
                normalH = channels.Height;
            }

            if (channels.MaskBgra != null)
            {
                using var maskBmp = ImageExtensions.CreateBgraUnpremulBitmap(channels.MaskBgra, channels.Width, channels.Height, flipVertical: false);
                using var maskEncoded = maskBmp.ConvertToStream(imageFormat);
                maskBytes = maskEncoded.ToArray();
                maskW = channels.Width;
                maskH = channels.Height;
            }

            avgMetallic = channels.AverageMetallic;
            avgSmoothness = channels.AverageSmoothness;
            hasCustomPbr = channels.HasCustomPbrScalars;
            compositedLayerCount = Array.FindAll(layers, layer => layer != null).Length;
            normalLayerCount = channels.NormalLayerCount;
            maskLayerCount = channels.MaskLayerCount;
        }

        private static T? Resolve<T>(PPtr<T> ptr) where T : Object
        {
            if (ptr == null || ptr.IsNull || !ptr.TryGetAssetsFile(out var file)) return null;
            if (file.TryGetObject(ptr.m_PathID, out var obj)) return obj as T;
            var manager = file.assetsManager;
            var handle = manager?.ProjectIndex.GetHandle(file, ptr.m_PathID);
            return handle == null ? null : manager!.ResolveHandle(handle) as T;
        }

        public static TerrainPaintLayer?[] ReadPaintLayers(TerrainData data, Func<SerializedFile, PPtr<TerrainLayer>, TerrainLayer?> resolve)
        {
            ArgumentNullException.ThrowIfNull(data);
            ArgumentNullException.ThrowIfNull(resolve);

            var db = data.m_SplatDatabase;
            if (db.m_TerrainLayers.Count == 0)
                return db.m_Splats.ConvertAll<TerrainPaintLayer?>(s => s == null || s.texture == null || s.texture.IsNull ? null :
                    new(data.assetsFile, s.texture, s.normalMap, null, s.tileSize, s.tileOffset, s.specularMetallic.W,
                        s.smoothness, 1, Vector4.Zero, new(1, 1, 1, 1), Vector4.Zero, new(1, 1, 1, 1))
                    {
                        SmoothnessFromDiffuseAlpha = false,
                        Specular = new Color(s.specularMetallic.X, s.specularMetallic.Y, s.specularMetallic.Z, 1f)
                    }).ToArray();
            return db.m_TerrainLayers.ConvertAll<TerrainPaintLayer?>(ptr =>
            {
                if (ptr == null || ptr.IsNull) return null;
                var layer = resolve(data.assetsFile, ptr) ?? throw new InvalidDataException($"Cannot read terrain layer {ptr.m_PathID} of '{data.m_Name}'.");
                return new(layer.assetsFile, layer.m_DiffuseTexture, layer.m_NormalMapTexture, layer.m_MaskMapTexture,
                    layer.m_TileSize, layer.m_TileOffset, layer.m_Metallic, layer.m_Smoothness, layer.m_NormalScale,
                    layer.m_DiffuseRemapMin, layer.m_DiffuseRemapMax, layer.m_MaskMapRemapMin, layer.m_MaskMapRemapMax)
                {
                    SmoothnessFromDiffuseAlpha = layer.m_SmoothnessFromDiffuseAlpha,
                    Specular = layer.m_Specular
                };
            }).ToArray();
        }

        internal static bool ValidateControlMapsAndUseImplicitSingleLayer(TerrainData data, TerrainPaintLayer?[] layers)
        {
            ArgumentNullException.ThrowIfNull(data);
            ArgumentNullException.ThrowIfNull(layers);

            var controls = data.m_SplatDatabase.m_AlphaTextures;
            if (layers.Length == 0)
            {
                throw new InvalidDataException($"TerrainData '{data.m_Name}' has {layers.Length} layers and {controls.Count} control maps.");
            }

            if (controls.Count == 0)
            {
                // A terrain with a single valid layer and no alphamap unambiguously applies full weight (1, 0, 0, 0) to layer 0.
                if (layers.Length == 1 && layers[0] != null)
                {
                    return true;
                }

                throw new InvalidDataException($"TerrainData '{data.m_Name}' has {layers.Length} layers and {controls.Count} control maps.");
            }

            if (controls.Count != (layers.Length + 3) / 4)
            {
                throw new InvalidDataException($"TerrainData '{data.m_Name}' has {layers.Length} layers and {controls.Count} control maps.");
            }

            return false;
        }

        internal static void ValidateLayerTiling(TerrainData data, TerrainPaintLayer layer, int layerIndex)
        {
            var tile = layer.TileSize;
            if (!(float.IsFinite(tile.X) && tile.X > 0f && float.IsFinite(tile.Y) && tile.Y > 0f))
            {
                throw new InvalidDataException($"Invalid tile size on terrain '{data.m_Name}', layer {layerIndex}.");
            }

            var offset = layer.TileOffset;
            if (!float.IsFinite(offset.X) || !float.IsFinite(offset.Y))
            {
                throw new InvalidDataException($"Invalid tile offset on terrain '{data.m_Name}', layer {layerIndex}.");
            }
        }

        public static (byte[] Bgra, int Width, int Height) CompositePaint(TerrainData data, TerrainPaintLayer?[] layers,
            Func<SerializedFile, PPtr<Texture2D>, Texture2D?> resolve, int maxSize, System.Threading.CancellationToken token = default)
        {
            var channels = CompositePaintChannels(data, layers, resolve, maxSize, compositeNormalMap: false, compositeMaskMap: false, token: token);
            return (channels.AlbedoBgra, channels.Width, channels.Height);
        }

        public static CompositedPaintChannels CompositePaintChannels(
            TerrainData data,
            TerrainPaintLayer?[] layers,
            Func<SerializedFile, PPtr<Texture2D>, Texture2D?> resolve,
            int maxSize,
            bool compositeNormalMap = true,
            bool compositeMaskMap = true,
            System.Threading.CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(data);
            ArgumentNullException.ThrowIfNull(layers);
            ArgumentNullException.ThrowIfNull(resolve);
            if (maxSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxSize), maxSize, "Maximum baked texture size must be positive.");
            }

            bool implicitSingleLayer = ValidateControlMapsAndUseImplicitSingleLayer(data, layers);
            var controls = data.m_SplatDatabase.m_AlphaTextures;

            (byte[] Pixels, int Width, int Height) DecodeRequired(SerializedFile owner, PPtr<Texture2D> ptr)
            {
                token.ThrowIfCancellationRequested();
                if (ptr == null || ptr.IsNull)
                {
                    throw new InvalidDataException($"Terrain '{data.m_Name}' has an empty texture reference.");
                }

                var texture = resolve(owner, ptr)
                    ?? throw new InvalidDataException($"Cannot resolve terrain texture {ptr.m_PathID} for '{data.m_Name}'.");
                return TryDecodeTextureBgraBottomUp(texture, unpackNormalMap: false)
                    ?? throw new InvalidDataException($"Cannot decode terrain texture '{texture.m_Name}' ({ptr.m_PathID}) for '{data.m_Name}'.");
            }

            (byte[] Pixels, int Width, int Height)? DecodeOptional(SerializedFile owner, PPtr<Texture2D>? ptr, bool unpackNormalMap)
            {
                token.ThrowIfCancellationRequested();
                if (ptr == null || ptr.IsNull) return null;
                var texture = resolve(owner, ptr);
                if (texture == null) return null;
                return TryDecodeTextureBgraBottomUp(texture, unpackNormalMap);
            }

            // Inspect layer metadata upfront (without decoding any layer textures yet) to allocate only needed channels.
            int activeLayerCount = 0;
            bool anyLayerNormal = false;
            bool anyLayerMask = false;
            bool anySmoothnessFromAlpha = false;
            bool anyCustomPbr = false;
            float firstMetallic = -1f, firstSmoothness = -1f;
            bool hasVaryingScalarPbr = false;

            for (int i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (layer == null) continue;
                ValidateLayerTiling(data, layer, i);
                activeLayerCount++;
                if (compositeNormalMap && layer.Normal != null && !layer.Normal.IsNull) anyLayerNormal = true;
                if (compositeMaskMap && layer.Mask != null && !layer.Mask.IsNull) anyLayerMask = true;
                if (compositeMaskMap && layer.SmoothnessFromDiffuseAlpha) anySmoothnessFromAlpha = true;
                float m = SanitizeUnitFloat(layer.Metallic, 0f);
                float s = SanitizeUnitFloat(layer.Smoothness, 0f);
                if (m > 1e-4f || s > 1e-4f || layer.SmoothnessFromDiffuseAlpha || (layer.Mask != null && !layer.Mask.IsNull))
                {
                    anyCustomPbr = true;
                }
                if (firstMetallic < 0f)
                {
                    firstMetallic = m;
                    firstSmoothness = s;
                }
                else if (MathF.Abs(m - firstMetallic) > 1e-3f || MathF.Abs(s - firstSmoothness) > 1e-3f)
                {
                    hasVaryingScalarPbr = true;
                }
            }

            bool emitMaskMap = compositeMaskMap && (anyLayerMask || anySmoothnessFromAlpha || (activeLayerCount > 1 && hasVaryingScalarPbr));
            var size = data.m_Heightmap.TerrainSize;

            if (implicitSingleLayer)
            {
                var layer0 = layers[0]!;
                var diffImg = DecodeRequired(layer0.File, layer0.Diffuse);
                var diffuseLayer = new DecodedSplatLayer
                {
                    BgraPixels = diffImg.Pixels, Width = diffImg.Width, Height = diffImg.Height,
                    TileSize = layer0.TileSize, TileOffset = layer0.TileOffset
                };

                int alphaResolution = data.m_SplatDatabase.m_AlphamapResolution;
                int sourceWidth = alphaResolution > 0 ? alphaResolution : diffuseLayer.Width;
                int sourceHeight = alphaResolution > 0 ? alphaResolution : diffuseLayer.Height;
                int outWidth = Math.Min(maxSize, sourceWidth);
                int outHeight = Math.Min(maxSize, sourceHeight);
                int pixelCount = checked(outWidth * outHeight);
                var singleBgra = new byte[checked(pixelCount * 4)];

                bool hasDiffuseRemap = HasNonIdentityRemap(layer0.DiffuseMin, layer0.DiffuseMax);
                byte[]? singleAlphaSmoothness = layer0.SmoothnessFromDiffuseAlpha && emitMaskMap && !anyLayerMask
                    ? new byte[pixelCount]
                    : null;
                for (int y = 0; y < outHeight; y++)
                {
                    token.ThrowIfCancellationRequested();
                    float v = 1f - (y + 0.5f) / outHeight;
                    float worldZ = v * size.Z;
                    int rowOffset = y * outWidth * 4;
                    int alphaRow = y * outWidth;
                    for (int x = 0; x < outWidth; x++)
                    {
                        float u = (x + 0.5f) / outWidth;
                        SampleLayerPixel(diffuseLayer, u * size.X, worldZ, out byte lr, out byte lg, out byte lb, out byte la);
                        if (hasDiffuseRemap)
                        {
                            lr = RemapChannel(lr, layer0.DiffuseMin.X, layer0.DiffuseMax.X);
                            lg = RemapChannel(lg, layer0.DiffuseMin.Y, layer0.DiffuseMax.Y);
                            lb = RemapChannel(lb, layer0.DiffuseMin.Z, layer0.DiffuseMax.Z);
                        }
                        if (singleAlphaSmoothness != null)
                        {
                            singleAlphaSmoothness[alphaRow + x] = la;
                        }
                        int dst = rowOffset + x * 4;
                        singleBgra[dst] = lb;
                        singleBgra[dst + 1] = lg;
                        singleBgra[dst + 2] = lr;
                        singleBgra[dst + 3] = 255;
                    }
                }

                // Release diffuse pixel buffer before decoding optional normal/mask maps.
                diffuseLayer = null;
                diffImg = default;

                byte[]? singleNormalBgra = null;
                int normalLayersDecoded = 0;
                if (anyLayerNormal)
                {
                    var normImg = DecodeOptional(layer0.File, layer0.Normal, unpackNormalMap: true);
                    if (normImg.HasValue)
                    {
                        normalLayersDecoded = 1;
                        var normLayer = new DecodedSplatLayer
                        {
                            BgraPixels = normImg.Value.Pixels, Width = normImg.Value.Width, Height = normImg.Value.Height,
                            TileSize = layer0.TileSize, TileOffset = layer0.TileOffset
                        };
                        float nScale = SanitizeNormalScale(layer0.NormalScale);
                        singleNormalBgra = new byte[checked(pixelCount * 4)];
                        for (int y = 0; y < outHeight; y++)
                        {
                            token.ThrowIfCancellationRequested();
                            float v = 1f - (y + 0.5f) / outHeight;
                            float worldZ = v * size.Z;
                            int rowOffset = y * outWidth * 4;
                            for (int x = 0; x < outWidth; x++)
                            {
                                float u = (x + 0.5f) / outWidth;
                                SampleLayerNormal(normLayer, u * size.X, worldZ, nScale, out float nx, out float ny, out float nz);
                                int dst = rowOffset + x * 4;
                                WriteTangentNormalBgra(singleNormalBgra, dst, nx, ny, nz);
                            }
                        }
                    }
                }

                byte[]? singleMaskBgra = null;
                int maskLayersDecoded = 0;
                double metalSum = 0.0, smoothSum = 0.0;
                if (emitMaskMap)
                {
                    var maskImg = DecodeOptional(layer0.File, layer0.Mask, unpackNormalMap: false);
                    if (maskImg.HasValue)
                    {
                        maskLayersDecoded = 1;
                        var maskLayer = new DecodedSplatLayer
                        {
                            BgraPixels = maskImg.Value.Pixels, Width = maskImg.Value.Width, Height = maskImg.Value.Height,
                            TileSize = layer0.TileSize, TileOffset = layer0.TileOffset
                        };
                        bool hasMaskRemap = HasNonIdentityRemap(layer0.MaskMin, layer0.MaskMax);
                        singleMaskBgra = new byte[checked(pixelCount * 4)];
                        for (int y = 0; y < outHeight; y++)
                        {
                            token.ThrowIfCancellationRequested();
                            float v = 1f - (y + 0.5f) / outHeight;
                            float worldZ = v * size.Z;
                            int rowOffset = y * outWidth * 4;
                            for (int x = 0; x < outWidth; x++)
                            {
                                float u = (x + 0.5f) / outWidth;
                                SampleLayerMask(maskLayer, u * size.X, worldZ, hasMaskRemap, layer0.MaskMin, layer0.MaskMax, out float metal, out float ao, out float smooth);
                                metalSum += metal;
                                smoothSum += smooth;
                                int dst = rowOffset + x * 4;
                                singleMaskBgra[dst] = 0;
                                singleMaskBgra[dst + 1] = ClampByte(ao * 255f);
                                singleMaskBgra[dst + 2] = ClampByte(metal * 255f);
                                singleMaskBgra[dst + 3] = ClampByte(smooth * 255f);
                            }
                        }
                    }
                    else if (singleAlphaSmoothness != null)
                    {
                        byte metalByte = ClampByte(SanitizeUnitFloat(layer0.Metallic, 0f) * 255f);
                        singleMaskBgra = new byte[checked(pixelCount * 4)];
                        for (int p = 0; p < pixelCount; p++)
                        {
                            byte sByte = singleAlphaSmoothness[p];
                            metalSum += metalByte / 255f;
                            smoothSum += sByte / 255f;
                            int dst = p * 4;
                            singleMaskBgra[dst] = 0;
                            singleMaskBgra[dst + 1] = 255;
                            singleMaskBgra[dst + 2] = metalByte;
                            singleMaskBgra[dst + 3] = sByte;
                        }
                    }
                }

                float avgM = maskLayersDecoded > 0 || singleAlphaSmoothness != null ? (float)(metalSum / pixelCount) : SanitizeUnitFloat(layer0.Metallic, 0f);
                float avgS = maskLayersDecoded > 0 || singleAlphaSmoothness != null ? (float)(smoothSum / pixelCount) : SanitizeUnitFloat(layer0.Smoothness, 0f);

                return new CompositedPaintChannels
                {
                    AlbedoBgra = singleBgra,
                    Width = outWidth,
                    Height = outHeight,
                    NormalBgra = singleNormalBgra,
                    MaskBgra = singleMaskBgra,
                    AverageMetallic = avgM,
                    AverageSmoothness = avgS,
                    HasCustomPbrScalars = anyCustomPbr || maskLayersDecoded > 0,
                    NormalLayerCount = normalLayersDecoded,
                    MaskLayerCount = maskLayersDecoded
                };
            }

            // Multi-layer splatmap: stream ONE layer's decoded textures at a time into bounded accumulation buffers (O(1 layer) peak RAM).
            var maps = controls.ConvertAll(ptr => DecodeRequired(data.assetsFile, ptr));
            int width = Math.Min(maxSize, maps[0].Width);
            int height = Math.Min(maxSize, maps[0].Height);
            int totalPixels = checked(width * height);

            var accR = new float[totalPixels];
            var accG = new float[totalPixels];
            var accB = new float[totalPixels];
            var accWeight = new float[totalPixels];
            float[]? accNx = anyLayerNormal ? new float[totalPixels] : null;
            float[]? accNy = anyLayerNormal ? new float[totalPixels] : null;
            float[]? accNz = anyLayerNormal ? new float[totalPixels] : null;
            float[]? accMetal = emitMaskMap ? new float[totalPixels] : null;
            float[]? accAo = emitMaskMap ? new float[totalPixels] : null;
            float[]? accSmooth = emitMaskMap ? new float[totalPixels] : null;

            ReadOnlySpan<int> channels = [2, 1, 0, 3]; // RGBA weights stored as BGRA bytes
            int decodedNormals = 0;
            int decodedMasks = 0;
            double globalMetalWeighted = 0.0;
            double globalSmoothWeighted = 0.0;
            double globalWeightTotal = 0.0;

            for (int i = 0; i < layers.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var map = maps[i / 4];
                int chOffset = channels[i % 4];
                var layer = layers[i];

                if (layer == null)
                {
                    // Preserve strict fail-loud behavior when any painted pixel references an empty layer slot.
                    for (int y = 0; y < height; y++)
                    {
                        float v = 1f - (y + 0.5f) / height;
                        int ty = Math.Clamp((int)(v * map.Height), 0, map.Height - 1);
                        int mapRow = ty * map.Width;
                        for (int x = 0; x < width; x++)
                        {
                            float u = (x + 0.5f) / width;
                            int tx = Math.Clamp((int)(u * map.Width), 0, map.Width - 1);
                            if (map.Pixels[(mapRow + tx) * 4 + chOffset] != 0)
                            {
                                throw new InvalidDataException($"Terrain '{data.m_Name}' paints an empty layer at index {i}.");
                            }
                        }
                    }
                    continue;
                }

                // Decode ONLY layer i's textures so peak RAM stays O(1 layer) instead of O(N layers).
                var diffImg = DecodeRequired(layer.File, layer.Diffuse);
                var diffLayer = new DecodedSplatLayer
                {
                    BgraPixels = diffImg.Pixels, Width = diffImg.Width, Height = diffImg.Height,
                    TileSize = layer.TileSize, TileOffset = layer.TileOffset
                };

                DecodedSplatLayer? normLayer = null;
                if (anyLayerNormal && layer.Normal != null && !layer.Normal.IsNull)
                {
                    var normImg = DecodeOptional(layer.File, layer.Normal, unpackNormalMap: true);
                    if (normImg.HasValue)
                    {
                        decodedNormals++;
                        normLayer = new DecodedSplatLayer
                        {
                            BgraPixels = normImg.Value.Pixels, Width = normImg.Value.Width, Height = normImg.Value.Height,
                            TileSize = layer.TileSize, TileOffset = layer.TileOffset
                        };
                    }
                }

                DecodedSplatLayer? maskLayer = null;
                if (emitMaskMap && layer.Mask != null && !layer.Mask.IsNull)
                {
                    var maskImg = DecodeOptional(layer.File, layer.Mask, unpackNormalMap: false);
                    if (maskImg.HasValue)
                    {
                        decodedMasks++;
                        maskLayer = new DecodedSplatLayer
                        {
                            BgraPixels = maskImg.Value.Pixels, Width = maskImg.Value.Width, Height = maskImg.Value.Height,
                            TileSize = layer.TileSize, TileOffset = layer.TileOffset
                        };
                    }
                }

                bool hasDiffuseRemap = HasNonIdentityRemap(layer.DiffuseMin, layer.DiffuseMax);
                bool hasMaskRemap = HasNonIdentityRemap(layer.MaskMin, layer.MaskMax);
                float nScale = SanitizeNormalScale(layer.NormalScale);
                float layerMetal = SanitizeUnitFloat(layer.Metallic, 0f);
                float layerSmooth = SanitizeUnitFloat(layer.Smoothness, 0f);

                for (int y = 0; y < height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    float v = 1f - (y + 0.5f) / height;
                    float worldZ = v * size.Z;
                    int ty = Math.Clamp((int)(v * map.Height), 0, map.Height - 1);
                    int mapRow = ty * map.Width;
                    int dstRow = y * width;

                    for (int x = 0; x < width; x++)
                    {
                        float u = (x + 0.5f) / width;
                        int tx = Math.Clamp((int)(u * map.Width), 0, map.Width - 1);
                        byte weight = map.Pixels[(mapRow + tx) * 4 + chOffset];
                        if (weight == 0) continue;

                        float worldX = u * size.X;
                        int pIdx = dstRow + x;

                        SampleLayerPixel(diffLayer, worldX, worldZ, out byte lr, out byte lg, out byte lb, out byte la);
                        if (hasDiffuseRemap)
                        {
                            lr = RemapChannel(lr, layer.DiffuseMin.X, layer.DiffuseMax.X);
                            lg = RemapChannel(lg, layer.DiffuseMin.Y, layer.DiffuseMax.Y);
                            lb = RemapChannel(lb, layer.DiffuseMin.Z, layer.DiffuseMax.Z);
                        }

                        accR[pIdx] += weight * lr;
                        accG[pIdx] += weight * lg;
                        accB[pIdx] += weight * lb;
                        accWeight[pIdx] += weight;

                        if (accNx != null)
                        {
                            if (normLayer != null)
                            {
                                SampleLayerNormal(normLayer, worldX, worldZ, nScale, out float nx, out float ny, out float nz);
                                accNx[pIdx] += weight * nx;
                                accNy![pIdx] += weight * ny;
                                accNz![pIdx] += weight * nz;
                            }
                            else
                            {
                                accNz![pIdx] += weight;
                            }
                        }

                        float mVal = layerMetal;
                        float aoVal = 1f;
                        float sVal = layer.SmoothnessFromDiffuseAlpha ? (la / 255f) : layerSmooth;
                        if (maskLayer != null)
                        {
                            SampleLayerMask(maskLayer, worldX, worldZ, hasMaskRemap, layer.MaskMin, layer.MaskMax, out mVal, out aoVal, out sVal);
                        }

                        if (accMetal != null)
                        {
                            accMetal[pIdx] += weight * mVal;
                            accAo![pIdx] += weight * aoVal;
                            accSmooth![pIdx] += weight * sVal;
                        }

                        globalMetalWeighted += weight * mVal;
                        globalSmoothWeighted += weight * sVal;
                        globalWeightTotal += weight;
                    }
                }
            }

            var bgra = new byte[checked(totalPixels * 4)];
            byte[]? normalBgra = decodedNormals > 0 ? new byte[checked(totalPixels * 4)] : null;
            byte[]? maskBgra = emitMaskMap ? new byte[checked(totalPixels * 4)] : null;

            for (int p = 0; p < totalPixels; p++)
            {
                int dst = p * 4;
                float total = accWeight[p];
                if (total > 0f)
                {
                    float invTotal = 1f / total;
                    bgra[dst] = ClampByte(accB[p] * invTotal);
                    bgra[dst + 1] = ClampByte(accG[p] * invTotal);
                    bgra[dst + 2] = ClampByte(accR[p] * invTotal);

                    if (normalBgra != null)
                    {
                        float nx = accNx![p] * invTotal;
                        float ny = accNy![p] * invTotal;
                        float nz = accNz![p] * invTotal;
                        float nLen = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                        if (nLen > 1e-6f)
                        {
                            float invLen = 1f / nLen;
                            WriteTangentNormalBgra(normalBgra, dst, nx * invLen, ny * invLen, nz * invLen);
                        }
                        else
                        {
                            WriteTangentNormalBgra(normalBgra, dst, 0f, 0f, 1f);
                        }
                    }

                    if (maskBgra != null)
                    {
                        maskBgra[dst] = 0;
                        maskBgra[dst + 1] = ClampByte(accAo![p] * invTotal * 255f);
                        maskBgra[dst + 2] = ClampByte(accMetal![p] * invTotal * 255f);
                        maskBgra[dst + 3] = ClampByte(accSmooth![p] * invTotal * 255f);
                    }
                }
                else
                {
                    if (normalBgra != null)
                    {
                        WriteTangentNormalBgra(normalBgra, dst, 0f, 0f, 1f);
                    }
                    if (maskBgra != null)
                    {
                        maskBgra[dst] = 0;
                        maskBgra[dst + 1] = 255;
                        maskBgra[dst + 2] = 0;
                        maskBgra[dst + 3] = 25;
                    }
                }
                bgra[dst + 3] = 255;
            }

            float avgMetallic = globalWeightTotal > 0.0 ? Math.Clamp((float)(globalMetalWeighted / globalWeightTotal), 0f, 1f) : 0f;
            float avgSmoothness = globalWeightTotal > 0.0 ? Math.Clamp((float)(globalSmoothWeighted / globalWeightTotal), 0f, 1f) : 0f;

            return new CompositedPaintChannels
            {
                AlbedoBgra = bgra,
                Width = width,
                Height = height,
                NormalBgra = normalBgra,
                MaskBgra = maskBgra,
                AverageMetallic = avgMetallic,
                AverageSmoothness = avgSmoothness,
                HasCustomPbrScalars = anyCustomPbr || decodedMasks > 0,
                NormalLayerCount = decodedNormals,
                MaskLayerCount = decodedMasks
            };
        }

        private static bool HasNonIdentityRemap(Vector4 min, Vector4 max)
        {
            // Synthetic/uninitialized TerrainLayer objects default both min & max to (0,0,0,0) -> treat as identity.
            bool allZero = min.X == 0f && min.Y == 0f && min.Z == 0f && min.W == 0f
                && max.X == 0f && max.Y == 0f && max.Z == 0f && max.W == 0f;
            if (allZero) return false;
            bool isIdentity = MathF.Abs(min.X) < 1e-5f && MathF.Abs(min.Y) < 1e-5f && MathF.Abs(min.Z) < 1e-5f && MathF.Abs(min.W) < 1e-5f
                && MathF.Abs(max.X - 1f) < 1e-5f && MathF.Abs(max.Y - 1f) < 1e-5f && MathF.Abs(max.Z - 1f) < 1e-5f && MathF.Abs(max.W - 1f) < 1e-5f;
            return !isIdentity;
        }

        private static byte RemapChannel(byte raw, float min, float max)
        {
            if (!float.IsFinite(min) || !float.IsFinite(max)) return raw;
            float v = min + (raw / 255f) * (max - min);
            return ClampByte(v * 255f);
        }

        private static float SanitizeUnitFloat(float value, float fallback)
            => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : fallback;

        private static float SanitizeNormalScale(float value)
            => float.IsFinite(value) && value > 0f ? Math.Clamp(value, 0.01f, 8f) : 1f;

        private static void SampleLayerNormal(DecodedSplatLayer layer, float worldX, float worldZ, float normalScale, out float nx, out float ny, out float nz)
        {
            SampleLayerPixel(layer, worldX, worldZ, out byte r, out byte g, out byte b);
            nx = (r * (2f / 255f) - 1f) * normalScale;
            ny = (g * (2f / 255f) - 1f) * normalScale;
            nz = b * (2f / 255f) - 1f;
            if (nz < 0.01f) nz = MathF.Sqrt(MathF.Max(0.0001f, 1f - Math.Clamp(nx * nx + ny * ny, 0f, 0.9999f)));
            float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len > 1e-6f)
            {
                float inv = 1f / len;
                nx *= inv; ny *= inv; nz *= inv;
            }
            else
            {
                nx = 0f; ny = 0f; nz = 1f;
            }
        }

        private static void SampleLayerMask(DecodedSplatLayer layer, float worldX, float worldZ, bool hasRemap, Vector4 min, Vector4 max, out float metallic, out float ao, out float smoothness)
        {
            float tu = Wrap01((worldX + layer.TileOffset.X) / layer.TileSize.X);
            float tv = Wrap01((worldZ + layer.TileOffset.Y) / layer.TileSize.Y);
            int sx = Math.Clamp((int)(tu * layer.Width), 0, layer.Width - 1);
            int sy = Math.Clamp((int)(tv * layer.Height), 0, layer.Height - 1);
            int off = (sy * layer.Width + sx) * 4;

            // Unity MaskMap RGBA (stored in BGRA8888): R=Metallic [off+2], G=AO [off+1], B=Height/Detail [off+0], A=Smoothness [off+3]
            float r = layer.BgraPixels[off + 2] / 255f;
            float g = layer.BgraPixels[off + 1] / 255f;
            float a = layer.BgraPixels[off + 3] / 255f;
            if (hasRemap)
            {
                r = min.X + r * (max.X - min.X);
                g = min.Y + g * (max.Y - min.Y);
                a = min.W + a * (max.W - min.W);
            }
            metallic = Math.Clamp(r, 0f, 1f);
            ao = Math.Clamp(g, 0f, 1f);
            smoothness = Math.Clamp(a, 0f, 1f);
        }

        private static void WriteTangentNormalBgra(byte[] bgra, int dst, float nx, float ny, float nz)
        {
            bgra[dst] = ClampByte((nz * 0.5f + 0.5f) * 255f);
            bgra[dst + 1] = ClampByte((ny * 0.5f + 0.5f) * 255f);
            bgra[dst + 2] = ClampByte((nx * 0.5f + 0.5f) * 255f);
            bgra[dst + 3] = 255;
        }

        private static void SampleLayerPixel(DecodedSplatLayer layer, float worldX, float worldZ, out byte r, out byte g, out byte b)
            => SampleLayerPixel(layer, worldX, worldZ, out r, out g, out b, out _);

        private static void SampleLayerPixel(DecodedSplatLayer layer, float worldX, float worldZ, out byte r, out byte g, out byte b, out byte a)
        {
            float tu = Wrap01((worldX + layer.TileOffset.X) / layer.TileSize.X);
            float tv = Wrap01((worldZ + layer.TileOffset.Y) / layer.TileSize.Y);
            int sx = Math.Clamp((int)(tu * layer.Width), 0, layer.Width - 1);
            int sy = Math.Clamp((int)(tv * layer.Height), 0, layer.Height - 1);
            int off = (sy * layer.Width + sx) * 4;

            b = layer.BgraPixels[off + 0];
            g = layer.BgraPixels[off + 1];
            r = layer.BgraPixels[off + 2];
            a = layer.BgraPixels[off + 3];
        }

        private static float Wrap01(float value)
        {
            if (!float.IsFinite(value))
            {
                return 0f;
            }

            float f = value - MathF.Floor(value);
            return f < 0f ? f + 1f : (f >= 1f ? 0f : f);
        }

        private static byte ClampByte(float value)
        {
            if (!float.IsFinite(value) || value <= 0f) return 0;
            if (value >= 255f) return 255;
            return (byte)(value + 0.5f);
        }

        private static (byte[] Pixels, int Width, int Height)? TryDecodeTextureBgraBottomUp(Texture2D? texture, bool unpackNormalMap = false)
        {
            if (texture == null || texture.m_Width <= 0 || texture.m_Height <= 0)
            {
                return null;
            }

            try
            {
                using var bmp = texture.ConvertToImage(flip: false, unpackNormalMap: unpackNormalMap, forceNormalMapUnpack: unpackNormalMap);
                if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
                {
                    return null;
                }

                var pixels = new byte[checked(bmp.Width * bmp.Height * 4)];
                bmp.CopyBgraPixelsTo(pixels);
                return (pixels, bmp.Width, bmp.Height);
            }
            catch (Exception ex)
            {
                Logger.Warning($"TerrainMeshConverter: failed to decode texture '{texture.m_Name}': {ex.Message}");
                return null;
            }
        }

    }
}
