using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio
{
    public readonly record struct TerrainPatch(int X, int Z, int Width, int Height);

    public sealed record TerrainPaintLayer(SerializedFile File, PPtr<Texture2D> Diffuse, PPtr<Texture2D>? Normal,
        PPtr<Texture2D>? Mask, Vector2 TileSize, Vector2 TileOffset, float Metallic, float Smoothness, float NormalScale,
        Vector4 DiffuseMin, Vector4 DiffuseMax, Vector4 MaskMin, Vector4 MaskMax);

    public sealed class TerrainConversionOptions
    {
        public int MaxGridResolution { get; init; } = TerrainMeshConverter.DefaultMaxGridResolution;
        public int MaxBakedTextureSize { get; init; } = TerrainMeshConverter.DefaultMaxBakedTextureSize;
        public ImageFormat ImageFormat { get; init; } = ImageFormat.Png;
        public bool CompositeSplatmap { get; init; } = true;
    }

    public sealed class TerrainMeshData
    {
        public required Vector3[] Positions { get; init; }
        public required Vector3[] Normals { get; init; }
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
        public int CompositedLayerCount { get; init; }
    }

    public sealed class TerrainConversionResult
    {
        public required ImportedMesh Mesh { get; init; }
        public required ImportedMaterial Material { get; init; }
        public ImportedTexture? Texture { get; init; }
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
        public const int MaxAllowedGridResolution = 513;
        public const int DefaultMaxBakedTextureSize = 1024;

        private sealed class DecodedSplatLayer
        {
            public required byte[] BgraPixels { get; init; }
            public required int Width { get; init; }
            public required int Height { get; init; }
            public required Vector2 TileSize { get; init; }
            public required Vector2 TileOffset { get; init; }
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
            TerrainPatch? patch = null)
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

            int maxGridRes = Math.Clamp(opts.MaxGridResolution, MinGridResolution, MaxAllowedGridResolution);
            var region = patch ?? new TerrainPatch(0, 0, srcW, srcH);
            if (region.Width < 2 || region.Height < 2 || region.X < 0 || region.Z < 0 ||
                region.X > srcW - region.Width || region.Z > srcH - region.Height)
                throw new ArgumentOutOfRangeException(nameof(patch));
            int gridW = Math.Min(region.Width, maxGridRes);
            int gridH = Math.Min(region.Height, maxGridRes);

            float terrainSizeX = (srcW - 1) * scale.X;
            float terrainSizeY = scale.Y;
            float terrainSizeZ = (srcH - 1) * scale.Z;
            var terrainSize = new Vector3(terrainSizeX, terrainSizeY, terrainSizeZ);

            // Unity stores normalized heights in [0..32766] (0x7FFE); tolerate 32767 if present.
            float invDenomTimesScaleY = HeightUnit(hm);

            int vertCount = gridW * gridH;
            var gridHeights = new float[vertCount];
            var positions = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];

            float invGridWm1 = 1f / (gridW - 1);
            float invGridHm1 = 1f / (gridH - 1);
            float cellSizeX = (region.Width - 1) * scale.X * invGridWm1;
            float cellSizeZ = (region.Height - 1) * scale.Z * invGridHm1;
            bool exactResolution = gridW == region.Width && gridH == region.Height;

            for (int gz = 0; gz < gridH; gz++)
            {
                float srcZf = region.Z + (exactResolution ? gz : gz * invGridHm1 * (region.Height - 1));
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
                    float srcXf = region.X + (exactResolution ? gx : gx * invGridWm1 * (region.Width - 1));
                    float u = srcXf / (srcW - 1);
                    float worldX = srcXf * scale.X;
                    float y;

                    if (exactResolution)
                    {
                        short raw = rawHeights[srcRow0 + region.X + gx];
                        y = Math.Clamp((int)raw, 0, 32767) * invDenomTimesScaleY;
                    }
                    else
                    {
                        int sx0 = (int)srcXf;
                        int sx1 = Math.Min(srcW - 1, sx0 + 1);
                        float tx = srcXf - sx0;

                        float h00 = Math.Clamp((int)rawHeights[srcRow0 + sx0], 0, 32767);
                        float h10 = Math.Clamp((int)rawHeights[srcRow0 + sx1], 0, 32767);
                        float h01 = Math.Clamp((int)rawHeights[srcRow1 + sx0], 0, 32767);
                        float h11 = Math.Clamp((int)rawHeights[srcRow1 + sx1], 0, 32767);

                        float h0 = h00 + (h10 - h00) * tx;
                        float h1 = h01 + (h11 - h01) * tx;
                        y = (h0 + (h1 - h0) * tz) * invDenomTimesScaleY;
                    }

                    int idx = rowOffset + gx;
                    gridHeights[idx] = y;
                    positions[idx] = new Vector3(worldX, y, worldZ);
                    uvs[idx] = new Vector2(u, v);
                }
            }

            // Compute smooth analytical vertex normals from finite height differences (dh/dx, dh/dz).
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
                    if (patch.HasValue && exactResolution && (gx == 0 || gz == 0 || gx == gridW - 1 || gz == gridH - 1))
                    {
                        // Use the adjacent patch's samples at shared edges.
                        int x = region.X + gx, z = region.Z + gz;
                        int left = Math.Max(0, x - 1), right = Math.Min(srcW - 1, x + 1);
                        int back = Math.Max(0, z - 1), front = Math.Min(srcH - 1, z + 1);
                        dhdx = (Sample(right, z) - Sample(left, z)) / ((right - left) * scale.X);
                        dhdz = (Sample(x, front) - Sample(x, back)) / ((front - back) * scale.Z);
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

            // Build Unity CW front-facing triangles (respecting TerrainData.m_Holes when present).
            int cellsX = gridW - 1;
            int cellsZ = gridH - 1;
            int holeW = srcW - 1;
            int holeH = srcH - 1;
            var holes = hm.m_Holes;
            bool hasHoles = holes != null && holeW > 0 && holeH > 0 && holes.Length >= holeW * holeH;

            var indicesList = new List<int>(cellsX * cellsZ * 6);
            int skippedHoles = 0;

            for (int cz = 0; cz < cellsZ; cz++)
            {
                int hz = hasHoles
                    ? region.Z + Math.Min((int)(((cz + 0.5f) / cellsZ) * (region.Height - 1)), region.Height - 2)
                    : 0;

                int row0 = cz * gridW;
                int row1 = (cz + 1) * gridW;

                for (int cx = 0; cx < cellsX; cx++)
                {
                    if (hasHoles)
                    {
                        int hx = region.X + Math.Min((int)(((cx + 0.5f) / cellsX) * (region.Width - 1)), region.Width - 2);
                        if (holes![hz * holeW + hx] == 0)
                        {
                            skippedHoles++;
                            continue;
                        }
                    }

                    int i00 = row0 + cx;
                    int i10 = row0 + cx + 1;
                    int i01 = row1 + cx;
                    int i11 = row1 + cx + 1;

                    // Unity left-handed CW winding facing +Y:
                    indicesList.Add(i00);
                    indicesList.Add(i01);
                    indicesList.Add(i11);

                    indicesList.Add(i00);
                    indicesList.Add(i11);
                    indicesList.Add(i10);
                }
            }

            byte[]? bakedAlbedoBytes = null;
            int bakedW = 0;
            int bakedH = 0;
            int compositedLayers = 0;

            if (opts.CompositeSplatmap)
            {
                bakedAlbedoBytes = TryCompositeSplatmapTexture(
                    data,
                    Math.Clamp(opts.MaxBakedTextureSize, 2, 4096),
                    opts.ImageFormat,
                    textureResolver,
                    layerResolver,
                    out bakedW,
                    out bakedH,
                    out compositedLayers);
            }

            return new TerrainMeshData
            {
                Positions = positions,
                Normals = normals,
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
                CompositedLayerCount = compositedLayers
            };

            float Sample(int x, int z) => Math.Max((short)0, rawHeights[z * srcW + x]) * invDenomTimesScaleY;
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
            var textureName = $"{safeBaseName}_TerrainAlbedo{opts.ImageFormat.GetFileExtension()}";

            var vertices = new List<ImportedVertex>(meshData.Positions.Length);
            for (int i = 0; i < meshData.Positions.Length; i++)
            {
                var p = meshData.Positions[i];
                var n = meshData.Normals[i];
                var uv = meshData.UVs[i];
                var uvChannels = new float[8][];
                uvChannels[0] = new[] { uv.X, uv.Y };

                vertices.Add(new ImportedVertex
                {
                    // Mirror X to match ModelConverter right-handed space.
                    Vertex = new Vector3(-p.X, p.Y, p.Z),
                    Normal = new Vector3(-n.X, n.Y, n.Z),
                    UV = uvChannels
                });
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
                hasTangent = false,
                hasColor = false
            };

            ImportedTexture? importedTexture = null;
            var importedMaterial = new ImportedMaterial
            {
                Name = materialName,
                Diffuse = meshData.BakedAlbedoBytes != null
                    ? new Color(1f, 1f, 1f, 1f)
                    : new Color(0.56f, 0.59f, 0.52f, 1f),
                Ambient = new Color(0.2f, 0.2f, 0.2f, 1f),
                Specular = new Color(0.04f, 0.04f, 0.04f, 1f),
                Emissive = new Color(0f, 0f, 0f, 1f),
                Metallic = 0f,
                Roughness = 0.90f,
                DoubleSided = false,
                UnityShaderMetadata = new ImportedUnityShaderMetadata
                {
                    ShaderName = "Nature/Terrain/Standard",
                    Classification = "Terrain"
                }
            };

            if (meshData.BakedAlbedoBytes is { Length: > 0 })
            {
                using var ms = new MemoryStream(meshData.BakedAlbedoBytes, writable: false);
                importedTexture = new ImportedTexture(ms, textureName);
                importedMaterial.Textures.Add(new ImportedMaterialTexture
                {
                    Name = textureName,
                    Dest = 0,
                    Offset = Vector2.Zero,
                    Scale = new Vector2(1f, 1f)
                });
                importedMaterial.UnityShaderMetadata.TextureProperties["_MainTex"] = textureName;
            }

            return new TerrainConversionResult
            {
                Mesh = importedMesh,
                Material = importedMaterial,
                Texture = importedTexture,
                MeshData = meshData
            };
        }

        private static byte[]? TryCompositeSplatmapTexture(
            TerrainData data, int maxTextureSize, ImageFormat imageFormat,
            Func<PPtr<Texture2D>, Texture2D?>? textureResolver, Func<PPtr<TerrainLayer>, TerrainLayer?>? layerResolver,
            out int outWidth, out int outHeight, out int compositedLayerCount)
        {
            outWidth = outHeight = compositedLayerCount = 0;
            var layers = ReadPaintLayers(data, (_, ptr) => layerResolver != null ? layerResolver(ptr) : Resolve(ptr));
            if (!Array.Exists(layers, layer => layer != null)) return null;
            var paint = CompositePaint(data, layers, (_, ptr) => textureResolver != null ? textureResolver(ptr) : Resolve(ptr), maxTextureSize);
            using var bitmap = ImageExtensions.CreateBgraUnpremulBitmap(paint.Bgra, paint.Width, paint.Height, flipVertical: false);
            using var encoded = bitmap.ConvertToStream(imageFormat);
            outWidth = paint.Width;
            outHeight = paint.Height;
            compositedLayerCount = Array.FindAll(layers, layer => layer != null).Length;
            return encoded.ToArray();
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
                        s.smoothness, 1, Vector4.Zero, new(1, 1, 1, 1), Vector4.Zero, new(1, 1, 1, 1))).ToArray();
            return db.m_TerrainLayers.ConvertAll<TerrainPaintLayer?>(ptr =>
            {
                if (ptr == null || ptr.IsNull) return null;
                var layer = resolve(data.assetsFile, ptr) ?? throw new InvalidDataException($"Cannot read terrain layer {ptr.m_PathID} of '{data.m_Name}'.");
                return new(layer.assetsFile, layer.m_DiffuseTexture, layer.m_NormalMapTexture, layer.m_MaskMapTexture,
                    layer.m_TileSize, layer.m_TileOffset, layer.m_Metallic, layer.m_Smoothness, layer.m_NormalScale,
                    layer.m_DiffuseRemapMin, layer.m_DiffuseRemapMax, layer.m_MaskMapRemapMin, layer.m_MaskMapRemapMax);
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
            ArgumentNullException.ThrowIfNull(data);
            ArgumentNullException.ThrowIfNull(layers);
            ArgumentNullException.ThrowIfNull(resolve);
            if (maxSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxSize), maxSize, "Maximum baked texture size must be positive.");
            }

            bool implicitSingleLayer = ValidateControlMapsAndUseImplicitSingleLayer(data, layers);
            var controls = data.m_SplatDatabase.m_AlphaTextures;

            (byte[] Pixels, int Width, int Height) Decode(SerializedFile owner, PPtr<Texture2D> ptr)
            {
                token.ThrowIfCancellationRequested();
                if (ptr == null || ptr.IsNull)
                {
                    throw new InvalidDataException($"Terrain '{data.m_Name}' has an empty texture reference.");
                }

                var texture = resolve(owner, ptr)
                    ?? throw new InvalidDataException($"Cannot resolve terrain texture {ptr.m_PathID} for '{data.m_Name}'.");
                return TryDecodeTextureBgraBottomUp(texture)
                    ?? throw new InvalidDataException($"Cannot decode terrain texture '{texture.m_Name}' ({ptr.m_PathID}) for '{data.m_Name}'.");
            }

            var maps = implicitSingleLayer ? null : controls.ConvertAll(ptr => Decode(data.assetsFile, ptr));
            var diffuse = new DecodedSplatLayer?[layers.Length];
            for (int i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (layer == null)
                {
                    continue;
                }

                ValidateLayerTiling(data, layer, i);
                var image = Decode(layer.File, layer.Diffuse);
                diffuse[i] = new DecodedSplatLayer
                {
                    BgraPixels = image.Pixels, Width = image.Width, Height = image.Height,
                    TileSize = layer.TileSize, TileOffset = layer.TileOffset
                };
            }

            var size = data.m_Heightmap.TerrainSize;
            if (implicitSingleLayer)
            {
                var singleLayer = diffuse[0]!;
                int alphaResolution = data.m_SplatDatabase.m_AlphamapResolution;
                int sourceWidth = alphaResolution > 0 ? alphaResolution : singleLayer.Width;
                int sourceHeight = alphaResolution > 0 ? alphaResolution : singleLayer.Height;
                int outWidth = Math.Min(maxSize, sourceWidth);
                int outHeight = Math.Min(maxSize, sourceHeight);
                var singleBgra = new byte[checked(outWidth * outHeight * 4)];
                for (int y = 0; y < outHeight; y++)
                {
                    token.ThrowIfCancellationRequested();
                    float v = 1f - (y + 0.5f) / outHeight;
                    float worldZ = v * size.Z;
                    int rowOffset = y * outWidth * 4;
                    for (int x = 0; x < outWidth; x++)
                    {
                        float u = (x + 0.5f) / outWidth;
                        SampleLayerPixel(singleLayer, u * size.X, worldZ, out byte lr, out byte lg, out byte lb);
                        int dst = rowOffset + x * 4;
                        singleBgra[dst] = lb;
                        singleBgra[dst + 1] = lg;
                        singleBgra[dst + 2] = lr;
                        singleBgra[dst + 3] = 255;
                    }
                }
                return (singleBgra, outWidth, outHeight);
            }

            int width = Math.Min(maxSize, maps![0].Width), height = Math.Min(maxSize, maps[0].Height);
            var bgra = new byte[checked(width * height * 4)];
            ReadOnlySpan<int> channels = [2, 1, 0, 3]; // RGBA weights stored as BGRA bytes
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                float v = 1 - (y + 0.5f) / height;
                for (int x = 0; x < width; x++)
                {
                    float u = (x + 0.5f) / width;
                    float r = 0, g = 0, b = 0, total = 0;
                    for (int i = 0; i < layers.Length; i++)
                    {
                        var map = maps[i / 4];
                        int tx = Math.Clamp((int)(u * map.Width), 0, map.Width - 1);
                        int ty = Math.Clamp((int)(v * map.Height), 0, map.Height - 1);
                        int texel = ty * map.Width + tx;
                        byte weight = map.Pixels[texel * 4 + channels[i % 4]];
                        if (weight == 0) continue;
                        var layer = diffuse[i] ?? throw new InvalidDataException($"Terrain '{data.m_Name}' paints an empty layer at index {i}.");
                        SampleLayerPixel(layer, u * size.X, v * size.Z, out byte lr, out byte lg, out byte lb);
                        r += weight * lr; g += weight * lg; b += weight * lb; total += weight;
                    }
                    int dst = (y * width + x) * 4;
                    if (total > 0)
                    {
                        bgra[dst] = ClampByte(b / total);
                        bgra[dst + 1] = ClampByte(g / total);
                        bgra[dst + 2] = ClampByte(r / total);
                    }
                    bgra[dst + 3] = 255;
                }
            }
            return (bgra, width, height);
        }

        private static void SampleLayerPixel(DecodedSplatLayer layer, float worldX, float worldZ, out byte r, out byte g, out byte b)
        {
            float tu = Wrap01((worldX + layer.TileOffset.X) / layer.TileSize.X);
            float tv = Wrap01((worldZ + layer.TileOffset.Y) / layer.TileSize.Y);
            int sx = Math.Clamp((int)(tu * layer.Width), 0, layer.Width - 1);
            int sy = Math.Clamp((int)(tv * layer.Height), 0, layer.Height - 1);
            int off = (sy * layer.Width + sx) * 4;

            // Bgra8888: [0]=B, [1]=G, [2]=R, [3]=A
            b = layer.BgraPixels[off + 0];
            g = layer.BgraPixels[off + 1];
            r = layer.BgraPixels[off + 2];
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

        private static (byte[] Pixels, int Width, int Height)? TryDecodeTextureBgraBottomUp(Texture2D? texture)
        {
            if (texture == null || texture.m_Width <= 0 || texture.m_Height <= 0)
            {
                return null;
            }

            try
            {
                using var bmp = texture.ConvertToImage(flip: false, unpackNormalMap: false, forceNormalMapUnpack: false);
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
