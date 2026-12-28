#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using SkiaSharp;

namespace AssetStudio;

public enum UnityTerrainExportMode
{
    ConvertedMesh = 0,
    NativeTerrainData = 1
}

public sealed class UnityProjectTerrainExportEntry
{
    public string TerrainName { get; init; } = string.Empty;
    public string SourceFile { get; init; } = string.Empty;
    public long PathId { get; init; }
    public string Mode { get; init; } = "ConvertedMesh";
    public string? FallbackReason { get; init; }
    public string? TerrainDataAssetPath { get; init; }
    public string? TerrainDataGuid { get; init; }
    public int TerrainLayerCount { get; init; }
    public int AlphamapTextureCount { get; init; }
    public bool HasHoles { get; init; }
    public int DetailPrototypeCount { get; init; }
    public int DetailPatchCount { get; init; }
    public int TreePrototypeCount { get; init; }
    public int TreeInstanceCount { get; init; }
    public int HeightmapResolution { get; init; }
    public float SizeX { get; init; }
    public float SizeY { get; init; }
    public float SizeZ { get; init; }
    public int GroupingId { get; init; }
    public bool AllowAutoConnect { get; init; }
    public string? LeftNeighborTerrain { get; init; }
    public string? TopNeighborTerrain { get; init; }
    public string? RightNeighborTerrain { get; init; }
    public string? BottomNeighborTerrain { get; init; }
    public int PlaceholderTreePrototypeCount { get; init; }
}

public sealed partial class UnityProjectExporterService
{
    internal const long TerrainDataMainObjectFileId = 15600000L;
    internal const long TerrainLayerMainObjectFileId = 1953259897L;
    private const int TerrainHexChunkShorts = 128; // 512 chars on stack
    private const int TerrainHexChunkBytes = 256;  // 512 chars on stack

    private sealed class ExportedTerrainLayerAsset
    {
        public TerrainLayer? SourceLayer { get; init; }
        public TerrainSplatPrototype? LegacySplat { get; init; }
        public required string SafeName { get; init; }
        public required string Guid { get; init; }
        public ExportedTextureAsset? DiffuseTexture { get; set; }
        public ExportedTextureAsset? NormalMapTexture { get; set; }
        public ExportedTextureAsset? MaskMapTexture { get; set; }
        public bool Exported { get; set; }
    }

    private sealed class ExportedNativeTerrainAsset
    {
        public required Terrain Terrain { get; init; }
        public required TerrainData TerrainData { get; init; }
        public required string SafeName { get; init; }
        public required string TerrainDataGuid { get; init; }
        public string OwnerGameObjectName { get; set; } = string.Empty;
        public Vector3 WorldPosition { get; set; }
        public string? LeftNeighborName { get; set; }
        public string? TopNeighborName { get; set; }
        public string? RightNeighborName { get; set; }
        public string? BottomNeighborName { get; set; }
        public string TerrainDataRelativeAssetPath { get; set; } = string.Empty;
        public ExportedMaterialAsset? MaterialTemplate { get; set; }
        public List<ExportedTerrainLayerAsset> Layers { get; } = new();
        public List<ExportedTextureAsset?> AlphamapTextures { get; } = new();
        public List<ExportedTextureAsset?> DetailPrototypeTextures { get; } = new();
        public List<string?> SynthesizedTreePrototypeGuids { get; } = new();
        public int PlaceholderTreePrototypeCount { get; set; }
        public string? HolesMaskTextureGuid { get; set; }
        public bool Exported { get; set; }
        public bool FellBackToMesh { get; set; }
        public string? FallbackReason { get; set; }
    }

    private static TerrainData BuildSafeFallbackTerrainDataForCorruptHeightmap(TerrainData source)
    {
        var fallback = (TerrainData)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TerrainData));
        fallback.assetsFile = source.assetsFile;
        fallback.m_PathID = source.m_PathID;
        fallback.type = ClassIDType.TerrainData;
        fallback.version = source.version;
        fallback.platform = source.platform;
        fallback.m_Name = source.m_Name ?? string.Empty;
        fallback.m_SplatDatabase = source.m_SplatDatabase ?? new TerrainSplatDatabase();
        fallback.m_DetailDatabase = source.m_DetailDatabase ?? new TerrainDetailDatabase();

        var srcHm = source.m_Heightmap;
        int w = srcHm != null && srcHm.EffectiveWidth >= 2 && srcHm.EffectiveWidth <= 257 ? srcHm.EffectiveWidth : 9;
        int h = srcHm != null && srcHm.EffectiveHeight >= 2 && srcHm.EffectiveHeight <= 257 ? srcHm.EffectiveHeight : 9;
        float sx = srcHm != null && float.IsFinite(srcHm.m_Scale.X) && srcHm.m_Scale.X > 0f ? srcHm.m_Scale.X : 1f;
        float sy = srcHm != null && float.IsFinite(srcHm.m_Scale.Y) && srcHm.m_Scale.Y >= 0f ? srcHm.m_Scale.Y : 1f;
        float sz = srcHm != null && float.IsFinite(srcHm.m_Scale.Z) && srcHm.m_Scale.Z > 0f ? srcHm.m_Scale.Z : 1f;

        var safeHeights = new short[w * h];
        if (srcHm?.m_Heights is { Length: > 0 } existing)
        {
            Array.Copy(existing, safeHeights, Math.Min(existing.Length, safeHeights.Length));
        }

        fallback.m_Heightmap = new TerrainHeightmap
        {
            m_Width = w,
            m_Height = h,
            m_Resolution = Math.Max(w, h),
            m_Scale = new Vector3(sx, sy, sz),
            m_Heights = safeHeights,
            m_Holes = Array.Empty<byte>()
        };
        return fallback;
    }

    private static Texture2D? ResolveTerrainTexture2D(PPtr<Texture2D>? ptr, ExportState state)
    {
        if (ptr == null || ptr.IsNull)
        {
            return null;
        }

        if (ptr.TryGet(out var direct) && direct != null)
        {
            return direct;
        }

        if (state.Options.ObjectResolver != null && ptr.TryGetAssetsFile(out var file) && file != null)
        {
            try
            {
                if (state.Options.ObjectResolver(file, 0, ptr.m_PathID) is Texture2D resolved)
                {
                    return resolved;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static TerrainLayer? ResolveTerrainLayerObject(PPtr<TerrainLayer>? ptr, ExportState state)
    {
        if (ptr == null || ptr.IsNull)
        {
            return null;
        }

        if (ptr.TryGet(out var direct) && direct != null)
        {
            return direct;
        }

        if (state.Options.ObjectResolver != null && ptr.TryGetAssetsFile(out var file) && file != null)
        {
            try
            {
                if (state.Options.ObjectResolver(file, 0, ptr.m_PathID) is TerrainLayer resolved)
                {
                    return resolved;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static ExportedTerrainLayerAsset RegisterTerrainLayerAsset(
        TerrainLayer layer,
        ExportState state)
    {
        if (state.TerrainLayersByRef.TryGetValue(layer, out var byRef))
        {
            return byRef;
        }

        var sfName = layer.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, layer.m_PathID);
        if (layer.m_PathID != 0 && state.TerrainLayersByKey.TryGetValue(key, out var existing))
        {
            state.TerrainLayersByRef[layer] = existing;
            return existing;
        }

        var safeName = state.AllocateUniqueAssetName(state.UsedTerrainLayerFileNames, layer.m_Name, "TerrainLayer", layer.m_PathID);
        var guid = ComputeUnityAssetGuid("terrain-layer", sfName, layer.m_PathID, safeName);
        var asset = new ExportedTerrainLayerAsset
        {
            SourceLayer = layer,
            SafeName = safeName,
            Guid = guid
        };

        if (state.Options.ExportTextures)
        {
            var diffuse = ResolveTerrainTexture2D(layer.m_DiffuseTexture, state);
            if (diffuse != null)
            {
                asset.DiffuseTexture = RegisterTextureAsset(diffuse, isNormalMap: false, state, isLinear: false);
            }

            var normal = ResolveTerrainTexture2D(layer.m_NormalMapTexture, state);
            if (normal != null)
            {
                asset.NormalMapTexture = RegisterTextureAsset(normal, isNormalMap: true, state, isLinear: true);
            }

            var mask = ResolveTerrainTexture2D(layer.m_MaskMapTexture, state);
            if (mask != null)
            {
                asset.MaskMapTexture = RegisterTextureAsset(mask, isNormalMap: false, state, isLinear: true);
            }
        }

        state.TerrainLayersByRef[layer] = asset;
        if (layer.m_PathID != 0)
        {
            state.TerrainLayersByKey[key] = asset;
        }
        state.TerrainLayersToExport.Add(asset);
        return asset;
    }

    private static ExportedTerrainLayerAsset RegisterLegacySplatAsTerrainLayer(
        TerrainSplatPrototype splat,
        string terrainSafeName,
        int index,
        string sourceFileName,
        long terrainPathId,
        ExportState state)
    {
        var safeName = state.AllocateUniqueAssetName(
            state.UsedTerrainLayerFileNames,
            $"{terrainSafeName}_Layer{index}",
            "TerrainLayer",
            terrainPathId * 31 + index);
        var guid = ComputeUnityAssetGuid("terrain-layer-legacy", sourceFileName, terrainPathId, $"{safeName}_{index}");
        var asset = new ExportedTerrainLayerAsset
        {
            LegacySplat = splat,
            SafeName = safeName,
            Guid = guid
        };

        if (state.Options.ExportTextures)
        {
            var diffuse = ResolveTerrainTexture2D(splat.texture, state);
            if (diffuse != null)
            {
                asset.DiffuseTexture = RegisterTextureAsset(diffuse, isNormalMap: false, state, isLinear: false);
            }

            var normal = ResolveTerrainTexture2D(splat.normalMap, state);
            if (normal != null)
            {
                asset.NormalMapTexture = RegisterTextureAsset(normal, isNormalMap: true, state, isLinear: true);
            }
        }

        state.TerrainLayersToExport.Add(asset);
        return asset;
    }

    private static ExportedNativeTerrainAsset RegisterNativeTerrainAsset(
        Terrain terrain,
        TerrainData terrainData,
        string? ownerGoName,
        ExportState state)
    {
        if (state.NativeTerrainsByRef.TryGetValue(terrainData, out var byRef))
        {
            return byRef;
        }

        var sfName = terrainData.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, terrainData.m_PathID);
        if (terrainData.m_PathID != 0 && state.NativeTerrainsByKey.TryGetValue(key, out var existing))
        {
            state.NativeTerrainsByRef[terrainData] = existing;
            return existing;
        }

        var rawName = !string.IsNullOrWhiteSpace(terrainData.m_Name)
            ? terrainData.m_Name
            : (!string.IsNullOrWhiteSpace(ownerGoName) ? $"{ownerGoName}_TerrainData" : $"TerrainData_{terrainData.m_PathID}");
        var safeName = state.AllocateUniqueAssetName(state.UsedTerrainDataFileNames, rawName, "TerrainData", terrainData.m_PathID);
        var tdGuid = ComputeUnityAssetGuid("terrain-data", sfName, terrainData.m_PathID, safeName);

        var asset = new ExportedNativeTerrainAsset
        {
            Terrain = terrain,
            TerrainData = terrainData,
            SafeName = safeName,
            TerrainDataGuid = tdGuid,
            OwnerGameObjectName = !string.IsNullOrWhiteSpace(ownerGoName) ? ownerGoName : safeName,
            WorldPosition = ComputeTerrainWorldPosition(terrain),
            TerrainDataRelativeAssetPath = $"Assets/Terrains/{safeName}.asset"
        };

        // Optional Terrain custom material template
        if (state.Options.ExportMaterials && terrain.m_MaterialTemplate != null && !terrain.m_MaterialTemplate.IsNull)
        {
            Material? mat = null;
            if (!terrain.m_MaterialTemplate.TryGet(out mat) && terrain.assetsFile != null)
            {
                mat = ResolveExternalOrLocalObject(terrain.assetsFile, terrain.m_MaterialTemplate.m_FileID, terrain.m_MaterialTemplate.m_PathID, state) as Material;
            }
            if (mat != null)
            {
                asset.MaterialTemplate = RegisterMaterialAsset(mat, state);
            }
        }

        // Register modern TerrainLayer assets or synthesize from legacy SplatPrototypes
        var splatDb = terrainData.m_SplatDatabase;
        if (splatDb != null)
        {
            if (splatDb.m_TerrainLayers is { Count: > 0 })
            {
                for (int i = 0; i < splatDb.m_TerrainLayers.Count; i++)
                {
                    var layerPtr = splatDb.m_TerrainLayers[i];
                    var layerObj = ResolveTerrainLayerObject(layerPtr, state);
                    if (layerObj != null)
                    {
                        asset.Layers.Add(RegisterTerrainLayerAsset(layerObj, state));
                    }
                    else if (layerPtr != null && !layerPtr.IsNull)
                    {
                        state.RecordAssetPartial(
                            "TerrainData",
                            tdNameForDiag(terrainData, safeName),
                            sfName,
                            terrainData.m_PathID,
                            "TerrainLayerUnresolved",
                            $"m_SplatDatabase.m_TerrainLayers[{i}]",
                            $"TerrainData '{safeName}' references stripped or missing TerrainLayer (fileID={layerPtr.m_FileID}, pathID={layerPtr.m_PathID}).");
                    }
                }
            }
            else if (splatDb.m_Splats is { Count: > 0 })
            {
                for (int i = 0; i < splatDb.m_Splats.Count; i++)
                {
                    var splat = splatDb.m_Splats[i];
                    if (splat != null)
                    {
                        asset.Layers.Add(RegisterLegacySplatAsTerrainLayer(splat, safeName, i, sfName, terrainData.m_PathID, state));
                    }
                }
            }

            if (state.Options.ExportTextures && splatDb.m_AlphaTextures is { Count: > 0 })
            {
                for (int i = 0; i < splatDb.m_AlphaTextures.Count; i++)
                {
                    var alphaPtr = splatDb.m_AlphaTextures[i];
                    var alphaTex = ResolveTerrainTexture2D(alphaPtr, state);
                    if (alphaTex != null)
                    {
                        // Alphamaps store linear splat weights across RGBA channels.
                        asset.AlphamapTextures.Add(RegisterTextureAsset(alphaTex, isNormalMap: false, state, isLinear: true));
                    }
                    else
                    {
                        asset.AlphamapTextures.Add(null);
                        if (alphaPtr != null && !alphaPtr.IsNull)
                        {
                            state.RecordAssetPartial(
                                "TerrainData",
                                tdNameForDiag(terrainData, safeName),
                                sfName,
                                terrainData.m_PathID,
                                "TerrainAlphamapUnresolved",
                                $"m_SplatDatabase.m_AlphaTextures[{i}]",
                                $"TerrainData '{safeName}' references stripped or missing alphamap Texture2D (fileID={alphaPtr.m_FileID}, pathID={alphaPtr.m_PathID}); emitted {{fileID: 0}}.");
                        }
                    }
                }
            }
        }

        // Register detail prototype textures and detail/tree prototype prefabs
        var detailDb = terrainData.m_DetailDatabase;
        if (detailDb?.m_DetailPrototypes is { Count: > 0 })
        {
            for (int i = 0; i < detailDb.m_DetailPrototypes.Count; i++)
            {
                var proto = detailDb.m_DetailPrototypes[i];
                if (state.Options.ExportTextures)
                {
                    var tex = proto != null ? ResolveTerrainTexture2D(proto.prototypeTexture, state) : null;
                    asset.DetailPrototypeTextures.Add(tex != null ? RegisterTextureAsset(tex, isNormalMap: false, state, isLinear: false) : null);
                }

                if (proto?.prototype != null && !proto.prototype.IsNull)
                {
                    RegisterTerrainPrototypePrefab(terrainData.assetsFile, proto.prototype, $"DetailPrototype_{i}", terrainData, safeName, state);
                }
            }
        }

        if (detailDb?.m_TreePrototypes is { Count: > 0 })
        {
            for (int i = 0; i < detailDb.m_TreePrototypes.Count; i++)
            {
                var treeProto = detailDb.m_TreePrototypes[i];
                bool resolvedRealPrefab = false;
                if (treeProto?.prefab != null && !treeProto.prefab.IsNull)
                {
                    resolvedRealPrefab = RegisterTerrainPrototypePrefab(terrainData.assetsFile, treeProto.prefab, $"TreePrototype_{i}", terrainData, safeName, state);
                }

                if (resolvedRealPrefab)
                {
                    asset.SynthesizedTreePrototypeGuids.Add(null);
                }
                else
                {
                    var placeholderName = state.AllocateUniqueAssetName(
                        state.UsedSynthesizedPrefabFileNames,
                        $"{safeName}_TreePrototype_{i}",
                        "TreePrototype",
                        terrainData.m_PathID * 31 + i);
                    var placeholderGuid = ComputeUnityAssetGuid("terrain-tree-placeholder", sfName, terrainData.m_PathID, $"{placeholderName}_{i}");
                    asset.SynthesizedTreePrototypeGuids.Add(placeholderGuid);
                    asset.PlaceholderTreePrototypeCount++;
                    state.SynthesizedTreePrefabsToExport.Add((placeholderName, placeholderGuid));

                    if (treeProto?.prefab == null || treeProto.prefab.IsNull)
                    {
                        state.RecordDiagnostic(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Info,
                            Outcome = ExportItemOutcome.Exported,
                            Code = "TerrainTreePrototypePlaceholder",
                            AssetName = tdNameForDiag(terrainData, safeName),
                            AssetType = "TerrainData",
                            SourceFile = sfName,
                            PathId = terrainData.m_PathID,
                            FieldOrResource = $"m_DetailDatabase.m_TreePrototypes[{i}]",
                            Message = $"TerrainData '{safeName}' tree prototype {i} had no serialized prefab reference; synthesized valid placeholder prefab 'Assets/Prefabs/{placeholderName}.prefab' so Unity preserves tree instances."
                        });
                    }
                }
            }
        }

        static string tdNameForDiag(TerrainData td, string fallback) => string.IsNullOrWhiteSpace(td.m_Name) ? fallback : td.m_Name;

        state.NativeTerrainsByRef[terrainData] = asset;
        if (terrainData.m_PathID != 0)
        {
            state.NativeTerrainsByKey[key] = asset;
        }
        state.NativeTerrainAssets.Add(asset);
        return asset;
    }

    private static void ExportNativeTerrains(
        ExportState state,
        string assetsDir,
        string texturesDir,
        CancellationToken cancellationToken)
    {
        if (state.TerrainLayersToExport.Count > 0)
        {
            var layersDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "TerrainLayers"));
            WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "TerrainLayers.meta"), "TerrainLayers");

            for (int i = 0; i < state.TerrainLayersToExport.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var layer = state.TerrainLayersToExport[i];
                var layerPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(layersDir, layer.SafeName + ".terrainlayer"));
                var metaPath = EnsureConfinedPath(state.RootDirWithSep, layerPath + ".meta");
                WriteTerrainLayerFileStreaming(layerPath, layer);
                WriteNativeAssetMetaFile(metaPath, layer.Guid, TerrainLayerMainObjectFileId);
                layer.Exported = true;
            }
        }

        if (state.NativeTerrainAssets.Count == 0)
        {
            return;
        }

        if (state.SynthesizedTreePrefabsToExport.Count > 0)
        {
            var prefabsDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Prefabs"));
            var prefabsMeta = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(assetsDir, "Prefabs.meta"));
            if (!File.Exists(prefabsMeta))
            {
                WriteFolderMeta(state.RootDirWithSep, prefabsMeta, "Prefabs");
            }

            var writtenPlaceholders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int p = 0; p < state.SynthesizedTreePrefabsToExport.Count; p++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (prefabName, prefabGuid) = state.SynthesizedTreePrefabsToExport[p];
                if (!writtenPlaceholders.Add(prefabGuid))
                {
                    continue;
                }

                var prefabPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(prefabsDir, prefabName + ".prefab"));
                if (!File.Exists(prefabPath))
                {
                    WritePlaceholderTreePrefabFile(prefabPath, prefabName);
                    WritePrefabMetaFile(EnsureConfinedPath(state.RootDirWithSep, prefabPath + ".meta"), prefabGuid);
                }
            }
        }

        ComputeNativeTerrainNeighbors(state);

        var terrainsDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Terrains"));
        WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "Terrains.meta"), "Terrains");

        for (int i = 0; i < state.NativeTerrainAssets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = state.NativeTerrainAssets[i];
            var td = asset.TerrainData;

            if (!td.HasValidHeightmap)
            {
                asset.FellBackToMesh = true;
                asset.FallbackReason = "MissingOrCorruptHeightmap";
                state.RecordAssetPartial(
                    "TerrainData",
                    td.m_Name ?? asset.SafeName,
                    td.assetsFile?.fileName,
                    td.m_PathID,
                    "NativeTerrainFallbackMissingHeightmap",
                    "m_Heightmap",
                    $"TerrainData '{asset.SafeName}' has missing or corrupt heightmap data; native TerrainData export skipped.");
                continue;
            }

            // Optional grayscale holes mask PNG for direct inspection alongside native m_Heightmap.m_Holes.
            if (state.Options.ExportTextures && td.m_Heightmap.m_Holes is { Length: > 0 } holesBytes)
            {
                int holesSide = Math.Max(1, td.m_Heightmap.EffectiveWidth - 1);
                if (holesSide > 0 && (long)holesSide * holesSide <= holesBytes.Length)
                {
                    var holesGuid = ComputeUnityAssetGuid("terrain-holes", td.assetsFile?.fileName, td.m_PathID, asset.SafeName + "_Holes");
                    var holesPngPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(texturesDir, asset.SafeName + "_Holes.png"));
                    if (TryWriteTerrainHolesMaskPng(holesPngPath, holesBytes, holesSide))
                    {
                        WriteTextureMetaFile(EnsureConfinedPath(state.RootDirWithSep, holesPngPath + ".meta"), holesGuid, isNormalMap: false, isLinear: true);
                        asset.HolesMaskTextureGuid = holesGuid;
                        state.TerrainHolesMasksExported++;
                    }
                }
            }

            var tdPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(terrainsDir, asset.SafeName + ".asset"));
            var tdMetaPath = EnsureConfinedPath(state.RootDirWithSep, tdPath + ".meta");

            try
            {
                WriteNativeTerrainDataFileStreaming(tdPath, asset, state, cancellationToken);
                WriteNativeAssetMetaFile(tdMetaPath, asset.TerrainDataGuid, TerrainDataMainObjectFileId);
                asset.Exported = true;
            }
            catch (OperationCanceledException)
            {
                AssetExportHelper.TryDeletePartialExport(tdPath);
                throw;
            }
            catch (Exception ex)
            {
                AssetExportHelper.TryDeletePartialExport(tdPath);
                Logger.Warning($"UnityProjectExporter: failed to export native TerrainData '{asset.SafeName}': {ex.Message}");
                state.RecordAssetFailure(
                    "TerrainData",
                    td.m_Name ?? asset.SafeName,
                    td.assetsFile?.fileName,
                    td.m_PathID,
                    "NativeTerrainDataWriteError",
                    asset.SafeName + ".asset",
                    $"Failed to write native TerrainData '{asset.SafeName}': {ex.Message}");
            }
        }

        TryWriteTerrainNeighborLinkerScript(state, assetsDir);
    }

    private static bool TryWriteTerrainHolesMaskPng(string pngPath, byte[] holes, int side)
    {
        try
        {
            SkiaGraphicsLifecycle.MarkUsed();
            using var bitmap = new SKBitmap(side, side, SKColorType.Rgba8888, SKAlphaType.Opaque);
            var pixels = bitmap.GetPixelSpan();
            for (int y = 0; y < side; y++)
            {
                // Flip vertically from Unity bottom-up to top-down PNG coordinates.
                int srcRow = (side - 1 - y) * side;
                int dstRow = y * side * 4;
                for (int x = 0; x < side; x++)
                {
                    byte v = holes[srcRow + x] != 0 ? (byte)255 : (byte)0;
                    int dst = dstRow + x * 4;
                    pixels[dst + 0] = v;
                    pixels[dst + 1] = v;
                    pixels[dst + 2] = v;
                    pixels[dst + 3] = 255;
                }
            }

            using var fs = new FileStream(pngPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize);
            bitmap.WriteToStream(fs, ImageFormat.Png);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteTerrainLayerFileStreaming(string layerPath, ExportedTerrainLayerAsset asset)
    {
        using var fs = new FileStream(layerPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        var layer = asset.SourceLayer;
        var legacy = asset.LegacySplat;

        string layerName = layer != null && !string.IsNullOrWhiteSpace(layer.m_Name) ? layer.m_Name : asset.SafeName;
        var tileSize = layer != null ? layer.m_TileSize : (legacy != null ? legacy.tileSize : new Vector2(15f, 15f));
        if (!float.IsFinite(tileSize.X) || tileSize.X <= 0f) tileSize = new Vector2(15f, tileSize.Y);
        if (!float.IsFinite(tileSize.Y) || tileSize.Y <= 0f) tileSize = new Vector2(tileSize.X, 15f);
        var tileOffset = layer != null ? layer.m_TileOffset : (legacy != null ? legacy.tileOffset : Vector2.Zero);
        var specular = layer != null
            ? layer.m_Specular
            : (legacy != null ? new Color(legacy.specularMetallic.X, legacy.specularMetallic.Y, legacy.specularMetallic.Z, 1f) : new Color(0f, 0f, 0f, 1f));
        float metallic = layer != null ? layer.m_Metallic : (legacy != null ? legacy.specularMetallic.W : 0f);
        float smoothness = layer != null ? layer.m_Smoothness : (legacy != null ? legacy.smoothness : 0f);
        float normalScale = layer != null ? layer.m_NormalScale : 1f;
        var diffMin = layer != null ? layer.m_DiffuseRemapMin : Vector4.Zero;
        var diffMax = layer != null ? layer.m_DiffuseRemapMax : new Vector4(1f, 1f, 1f, 1f);
        var maskMin = layer != null ? layer.m_MaskMapRemapMin : Vector4.Zero;
        var maskMax = layer != null ? layer.m_MaskMapRemapMax : new Vector4(1f, 1f, 1f, 1f);
        bool smoothFromAlpha = layer != null && layer.m_SmoothnessFromDiffuseAlpha;

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.Write("--- !u!1953259897 &");
        WriteInvariant(sw, TerrainLayerMainObjectFileId);
        sw.WriteLine();
        sw.WriteLine("TerrainLayer:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, layerName);
        sw.WriteLine();
        WriteTexture2DAssetRefLine(sw, "  m_DiffuseTexture: ", asset.DiffuseTexture);
        WriteTexture2DAssetRefLine(sw, "  m_NormalMapTexture: ", asset.NormalMapTexture);
        WriteTexture2DAssetRefLine(sw, "  m_MaskMapTexture: ", asset.MaskMapTexture);
        sw.Write("  m_TileSize: {x: ");
        WriteFloat(sw, tileSize.X, 15f);
        sw.Write(", y: ");
        WriteFloat(sw, tileSize.Y, 15f);
        sw.WriteLine("}");
        sw.Write("  m_TileOffset: {x: ");
        WriteFloat(sw, tileOffset.X);
        sw.Write(", y: ");
        WriteFloat(sw, tileOffset.Y);
        sw.WriteLine("}");
        sw.Write("  m_Specular: {r: ");
        WriteFloat(sw, specular.R);
        sw.Write(", g: ");
        WriteFloat(sw, specular.G);
        sw.Write(", b: ");
        WriteFloat(sw, specular.B);
        sw.Write(", a: ");
        WriteFloat(sw, specular.A, 1f);
        sw.WriteLine("}");
        sw.Write("  m_Metallic: ");
        WriteFloat(sw, metallic);
        sw.WriteLine();
        sw.Write("  m_Smoothness: ");
        WriteFloat(sw, smoothness);
        sw.WriteLine();
        sw.Write("  m_NormalScale: ");
        WriteFloat(sw, normalScale, 1f);
        sw.WriteLine();
        WriteVector4Line(sw, "  m_DiffuseRemapMin: ", diffMin);
        WriteVector4Line(sw, "  m_DiffuseRemapMax: ", diffMax);
        WriteVector4Line(sw, "  m_MaskMapRemapMin: ", maskMin);
        WriteVector4Line(sw, "  m_MaskMapRemapMax: ", maskMax);
        sw.Write("  m_SmoothnessFromDiffuseAlpha: ");
        sw.WriteLine(smoothFromAlpha ? "1" : "0");
    }

    private static void WriteNativeTerrainDataFileStreaming(
        string tdPath,
        ExportedNativeTerrainAsset asset,
        ExportState state,
        CancellationToken cancellationToken)
    {
        var td = asset.TerrainData;
        var splatDb = td.m_SplatDatabase ?? new TerrainSplatDatabase();
        var detailDb = td.m_DetailDatabase ?? new TerrainDetailDatabase();
        var hm = td.m_Heightmap;

        using var fs = new FileStream(tdPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SceneStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.Write("--- !u!156 &");
        WriteInvariant(sw, TerrainDataMainObjectFileId);
        sw.WriteLine();
        sw.WriteLine("TerrainData:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, string.IsNullOrWhiteSpace(td.m_Name) ? asset.SafeName : td.m_Name);
        sw.WriteLine();

        // 1) m_SplatDatabase (layers + alphamap Texture2D refs; serializedVersion: 2 required by Unity 2022.3+ TerrainData!)
        sw.WriteLine("  m_SplatDatabase:");
        sw.WriteLine("    serializedVersion: 2");
        if (asset.Layers.Count == 0)
        {
            sw.WriteLine("    m_TerrainLayers: []");
        }
        else
        {
            sw.WriteLine("    m_TerrainLayers:");
            for (int i = 0; i < asset.Layers.Count; i++)
            {
                var l = asset.Layers[i];
                sw.Write("    - {fileID: ");
                WriteInvariant(sw, TerrainLayerMainObjectFileId);
                sw.Write(", guid: ");
                sw.Write(l.Guid);
                sw.WriteLine(", type: 2}");
            }
        }

        if (asset.AlphamapTextures.Count == 0)
        {
            sw.WriteLine("    m_AlphaTextures: []");
        }
        else
        {
            sw.WriteLine("    m_AlphaTextures:");
            for (int i = 0; i < asset.AlphamapTextures.Count; i++)
            {
                var alphaTex = asset.AlphamapTextures[i];
                if (alphaTex != null && alphaTex.Exported)
                {
                    sw.Write("    - {fileID: 2800000, guid: ");
                    sw.Write(alphaTex.Guid);
                    sw.WriteLine(", type: 3}");
                }
                else
                {
                    sw.WriteLine("    - {fileID: 0}");
                }
            }
        }

        int alphaRes = splatDb.m_AlphamapResolution > 0
            ? splatDb.m_AlphamapResolution
            : (asset.AlphamapTextures.Count > 0 && asset.AlphamapTextures[0] != null
                ? Math.Max(16, asset.AlphamapTextures[0]!.Texture.m_Width)
                : 512);
        int baseRes = splatDb.m_BaseMapResolution > 0 ? splatDb.m_BaseMapResolution : 1024;
        sw.Write("    m_AlphamapResolution: ");
        WriteInvariant(sw, alphaRes);
        sw.WriteLine();
        sw.Write("    m_BaseMapResolution: ");
        WriteInvariant(sw, baseRes);
        sw.WriteLine();

        // 2) m_DetailDatabase (patches, detail prototypes, tree instances streamed O(1) memory, tree prototypes)
        sw.WriteLine("  m_DetailDatabase:");
        sw.WriteLine("    serializedVersion: 5");
        if (detailDb.m_Patches == null || detailDb.m_Patches.Count == 0)
        {
            sw.WriteLine("    m_Patches: []");
        }
        else
        {
            sw.WriteLine("    m_Patches:");
            for (int p = 0; p < detailDb.m_Patches.Count; p++)
            {
                if ((p & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                var patch = detailDb.m_Patches[p] ?? TerrainDetailPatch.Empty;
                sw.WriteLine("    - serializedVersion: 2");
                sw.Write("      layerIndices:");
                WriteRawBytesHexStreaming(sw, patch.layerIndices);
                sw.Write("      coverage:");
                WriteRawBytesHexStreaming(sw, patch.numberOfObjects);
            }
        }

        if (detailDb.m_DetailPrototypes == null || detailDb.m_DetailPrototypes.Count == 0)
        {
            sw.WriteLine("    m_DetailPrototypes: []");
        }
        else
        {
            sw.WriteLine("    m_DetailPrototypes:");
            for (int i = 0; i < detailDb.m_DetailPrototypes.Count; i++)
            {
                var dp = detailDb.m_DetailPrototypes[i];
                var dpTex = i < asset.DetailPrototypeTextures.Count ? asset.DetailPrototypeTextures[i] : null;
                sw.WriteLine("    - serializedVersion: 2");
                sw.Write("      prototype: ");
                WriteTreePrototypePrefabRef(sw, td.assetsFile, dp.prototype, state);
                sw.WriteLine();
                WriteTexture2DAssetRefLine(sw, "      prototypeTexture: ", dpTex);
                sw.Write("      minWidth: "); WriteFloat(sw, dp.minWidth, 1f); sw.WriteLine();
                sw.Write("      maxWidth: "); WriteFloat(sw, dp.maxWidth, 2f); sw.WriteLine();
                sw.Write("      minHeight: "); WriteFloat(sw, dp.minHeight, 1f); sw.WriteLine();
                sw.Write("      maxHeight: "); WriteFloat(sw, dp.maxHeight, 2f); sw.WriteLine();
                sw.Write("      noiseSeed: "); WriteInvariant(sw, (int)MathF.Round(float.IsFinite(dp.noiseSeed) ? dp.noiseSeed : 0f)); sw.WriteLine();
                sw.Write("      noiseSpread: "); WriteFloat(sw, dp.noiseSpread, 0.1f); sw.WriteLine();
                sw.Write("      holeTestRadius: "); WriteFloat(sw, dp.holeEdgePadding); sw.WriteLine();
                sw.Write("      density: "); WriteFloat(sw, dp.density, 1f); sw.WriteLine();
                sw.Write("      healthyColor: {r: "); WriteFloat(sw, dp.healthyColor.R);
                sw.Write(", g: "); WriteFloat(sw, dp.healthyColor.G);
                sw.Write(", b: "); WriteFloat(sw, dp.healthyColor.B);
                sw.Write(", a: "); WriteFloat(sw, dp.healthyColor.A, 1f); sw.WriteLine("}");
                sw.Write("      dryColor: {r: "); WriteFloat(sw, dp.dryColor.R);
                sw.Write(", g: "); WriteFloat(sw, dp.dryColor.G);
                sw.Write(", b: "); WriteFloat(sw, dp.dryColor.B);
                sw.Write(", a: "); WriteFloat(sw, dp.dryColor.A, 1f); sw.WriteLine("}");
                sw.Write("      lightmapFactor: "); WriteFloat(sw, dp.lightmapFactor, 1f); sw.WriteLine();
                sw.Write("      renderMode: "); WriteInvariant(sw, dp.renderMode); sw.WriteLine();
                sw.Write("      usePrototypeMesh: "); WriteInvariant(sw, dp.usePrototypeMesh); sw.WriteLine();
                sw.Write("      useInstancing: "); WriteInvariant(sw, dp.useInstancing); sw.WriteLine();
                sw.Write("      useDensityScaling: "); WriteInvariant(sw, dp.useDensityScaling); sw.WriteLine();
                sw.Write("      alignToGround: "); WriteFloat(sw, dp.alignToGround); sw.WriteLine();
                sw.Write("      positionJitter: "); WriteFloat(sw, dp.positionJitter); sw.WriteLine();
                sw.Write("      targetCoverage: "); WriteFloat(sw, dp.density > 0f ? dp.density : 1f, 1f); sw.WriteLine();
            }
        }

        int patchSamples = detailDb.m_PatchSamples > 0 ? detailDb.m_PatchSamples : 16;
        int detailResolution = detailDb.m_PatchCount > 0 ? detailDb.m_PatchCount * patchSamples : 0;
        sw.Write("    m_PatchCount: "); WriteInvariant(sw, detailDb.m_PatchCount); sw.WriteLine();
        sw.Write("    m_PatchSamples: "); WriteInvariant(sw, patchSamples); sw.WriteLine();
        sw.Write("    m_DetailResolution: "); WriteInvariant(sw, detailResolution); sw.WriteLine();
        sw.Write("    WavingGrassTint: {r: "); WriteFloat(sw, detailDb.WavingGrassTint.R);
        sw.Write(", g: "); WriteFloat(sw, detailDb.WavingGrassTint.G);
        sw.Write(", b: "); WriteFloat(sw, detailDb.WavingGrassTint.B);
        sw.Write(", a: "); WriteFloat(sw, detailDb.WavingGrassTint.A); sw.WriteLine("}");
        sw.Write("    m_WavingGrassStrength: "); WriteFloat(sw, detailDb.m_WavingGrassStrength, 0.5f); sw.WriteLine();
        sw.Write("    m_WavingGrassAmount: "); WriteFloat(sw, detailDb.m_WavingGrassAmount, 0.5f); sw.WriteLine();
        sw.Write("    m_WavingGrassSpeed: "); WriteFloat(sw, detailDb.m_WavingGrassSpeed, 0.5f); sw.WriteLine();
        sw.Write("    m_DetailScatterMode: "); WriteInvariant(sw, detailDb.m_DetailScatterMode); sw.WriteLine();

        // Stream m_TreeInstances one by one in strictly O(1) memory (handles 100k+ trees effortlessly!)
        if (detailDb.m_TreeInstances == null || detailDb.m_TreeInstances.Count == 0)
        {
            sw.WriteLine("    m_TreeInstances: []");
        }
        else
        {
            sw.WriteLine("    m_TreeInstances:");
            var trees = detailDb.m_TreeInstances;
            for (int t = 0; t < trees.Count; t++)
            {
                if ((t & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                var ti = trees[t];
                sw.Write("    - position: {x: ");
                WriteFloat(sw, ti.position.X);
                sw.Write(", y: ");
                WriteFloat(sw, ti.position.Y);
                sw.Write(", z: ");
                WriteFloat(sw, ti.position.Z);
                sw.WriteLine("}");
                sw.Write("      widthScale: "); WriteFloat(sw, ti.widthScale, 1f); sw.WriteLine();
                sw.Write("      heightScale: "); WriteFloat(sw, ti.heightScale, 1f); sw.WriteLine();
                sw.Write("      rotation: "); WriteFloat(sw, ti.rotation); sw.WriteLine();
                sw.WriteLine("      color:");
                sw.WriteLine("        serializedVersion: 2");
                sw.Write("        rgba: "); WriteInvariant(sw, ti.color == 0 ? 0xFFFFFFFFu : ti.color); sw.WriteLine();
                sw.WriteLine("      lightmapColor:");
                sw.WriteLine("        serializedVersion: 2");
                sw.Write("        rgba: "); WriteInvariant(sw, ti.lightmapColor == 0 ? 0xFFFFFFFFu : ti.lightmapColor); sw.WriteLine();
                sw.Write("      index: "); WriteInvariant(sw, ti.index); sw.WriteLine();
            }
        }

        if (detailDb.m_TreePrototypes == null || detailDb.m_TreePrototypes.Count == 0)
        {
            sw.WriteLine("    m_TreePrototypes: []");
        }
        else
        {
            sw.WriteLine("    m_TreePrototypes:");
            for (int t = 0; t < detailDb.m_TreePrototypes.Count; t++)
            {
                var tp = detailDb.m_TreePrototypes[t];
                string? fallbackGuid = t < asset.SynthesizedTreePrototypeGuids.Count ? asset.SynthesizedTreePrototypeGuids[t] : null;
                sw.Write("    - prefab: ");
                WriteTreePrototypePrefabRef(sw, td.assetsFile, tp.prefab, state, fallbackGuid);
                sw.WriteLine();
                sw.Write("      bendFactor: "); WriteFloat(sw, tp.bendFactor); sw.WriteLine();
                sw.Write("      navMeshLod: "); WriteInvariant(sw, tp.navMeshLod); sw.WriteLine();
            }
        }

        sw.WriteLine("    m_PreloadTextureAtlasData: []");

        // 3) m_Heightmap (streamed row-by-row from short[] and byte[] with zero intermediate string allocations!)
        int width = hm.EffectiveWidth;
        int height = hm.EffectiveHeight;
        int resolution = hm.m_Resolution > 0 ? hm.m_Resolution : Math.Max(width, height);
        int levels = (hm.m_Levels >= 0 && hm.m_Levels <= 12 && (16 << hm.m_Levels) + 1 == resolution)
            ? hm.m_Levels
            : ComputeHeightmapLevels(resolution);

        sw.WriteLine("  m_Heightmap:");
        sw.WriteLine("    serializedVersion: 5");
        sw.Write("    m_Heights:");
        WriteHeightmapHeightsHexRowByRowStreaming(sw, hm.m_Heights, width, height, cancellationToken);

        sw.Write("    m_Holes:");
        WriteRawBytesHexStreaming(sw, hm.m_Holes, cancellationToken);
        sw.Write("    m_HolesLOD:");
        WriteTerrainHolesLodHexStreaming(sw, hm.m_Holes, Math.Max(0, width - 1), levels, cancellationToken);
        sw.Write("    m_EnableHolesTextureCompression: ");
        sw.WriteLine(hm.m_EnableHolesTextureCompression ? "1" : "0");
        sw.WriteLine("    m_PrecomputedError: []");
        sw.WriteLine("    m_MinMaxPatchHeights: []");
        sw.Write("    m_Resolution: "); WriteInvariant(sw, resolution); sw.WriteLine();
        sw.Write("    m_HeightmapResolution: "); WriteInvariant(sw, resolution); sw.WriteLine();
        sw.Write("    m_Levels: "); WriteInvariant(sw, levels); sw.WriteLine();
        sw.Write("    m_Thickness: "); WriteFloat(sw, hm.m_Thickness, 1f); sw.WriteLine();
        sw.Write("    m_Scale: {x: ");
        WriteFloat(sw, hm.m_Scale.X, 1f);
        sw.Write(", y: ");
        WriteFloat(sw, hm.m_Scale.Y, 1f);
        sw.Write(", z: ");
        WriteFloat(sw, hm.m_Scale.Z, 1f);
        sw.WriteLine("}");
        sw.WriteLine("  m_PreloadShaders: []");
    }

    private static void WriteHeightmapHeightsHexRowByRowStreaming(
        StreamWriter sw,
        short[] heights,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        if (heights == null || heights.Length == 0 || width <= 0 || height <= 0)
        {
            sw.WriteLine(" ");
            return;
        }

        int totalSamples = (int)Math.Min((long)heights.Length, (long)width * height);
        sw.Write(' ');
        Span<char> hexBuf = stackalloc char[TerrainHexChunkShorts * 4];
        var hex = LowerHexDigits;

        for (int row = 0; row < height; row++)
        {
            if ((row & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            int rowStart = row * width;
            if (rowStart >= totalSamples) break;
            int rowLen = Math.Min(width, totalSamples - rowStart);

            for (int col = 0; col < rowLen; col += TerrainHexChunkShorts)
            {
                int chunk = Math.Min(TerrainHexChunkShorts, rowLen - col);
                int dst = 0;
                int baseIdx = rowStart + col;
                for (int k = 0; k < chunk; k++)
                {
                    ushort u = unchecked((ushort)heights[baseIdx + k]);
                    byte lo = (byte)(u & 0xFF);
                    byte hi = (byte)(u >> 8);
                    hexBuf[dst++] = hex[lo >> 4];
                    hexBuf[dst++] = hex[lo & 0xF];
                    hexBuf[dst++] = hex[hi >> 4];
                    hexBuf[dst++] = hex[hi & 0xF];
                }
                sw.Write(hexBuf[..dst]);
            }
        }

        sw.WriteLine();
    }

    private static void WriteRawBytesHexStreaming(
        StreamWriter sw,
        byte[]? data,
        CancellationToken cancellationToken = default)
    {
        if (data == null || data.Length == 0)
        {
            sw.WriteLine(" ");
            return;
        }

        sw.Write(' ');
        Span<char> hexBuf = stackalloc char[TerrainHexChunkBytes * 2];
        var hex = LowerHexDigits;

        for (int offset = 0; offset < data.Length; offset += TerrainHexChunkBytes)
        {
            if ((offset & 0x7FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            int chunk = Math.Min(TerrainHexChunkBytes, data.Length - offset);
            int dst = 0;
            for (int j = 0; j < chunk; j++)
            {
                byte b = data[offset + j];
                hexBuf[dst++] = hex[b >> 4];
                hexBuf[dst++] = hex[b & 0xF];
            }
            sw.Write(hexBuf[..dst]);
        }

        sw.WriteLine();
    }

    private static bool RegisterTerrainPrototypePrefab(
        SerializedFile? ownerFile,
        PPtr<GameObject> prefabPtr,
        string fieldLabel,
        TerrainData terrainData,
        string safeTerrainName,
        ExportState state)
    {
        if (TryLookupLocalFileId(ownerFile, prefabPtr.m_FileID, prefabPtr.m_PathID, state, out _))
        {
            return true;
        }

        var sfName = ResolvePPtrFileName(ownerFile, prefabPtr.m_FileID);
        var key = (sfName, prefabPtr.m_PathID);
        if (state.PrefabAssetGuidsByKey.ContainsKey(key))
        {
            return true;
        }

        GameObject? resolvedGo = null;
        if (!prefabPtr.TryGet(out resolvedGo) && ownerFile != null)
        {
            resolvedGo = ResolveExternalOrLocalObject(ownerFile, prefabPtr.m_FileID, prefabPtr.m_PathID, state) as GameObject;
        }

        if (resolvedGo != null)
        {
            var prefabSafeName = SanitizeFileName(resolvedGo.m_Name, $"{safeTerrainName}_{fieldLabel}");
            var guid = ComputeUnityAssetGuid("terrain-prefab", resolvedGo.assetsFile?.fileName ?? sfName, resolvedGo.m_PathID, prefabSafeName);
            state.PrefabAssetGuidsByKey[key] = guid;
            state.PrefabAssetGuidsByKey[(resolvedGo.assetsFile?.fileName ?? string.Empty, resolvedGo.m_PathID)] = guid;

            bool alreadyQueued = false;
            for (int i = 0; i < state.NestedBasePrefabsToExport.Count; i++)
            {
                if (ReferenceEquals(state.NestedBasePrefabsToExport[i].Root, resolvedGo))
                {
                    alreadyQueued = true;
                    break;
                }
            }
            if (!alreadyQueued)
            {
                state.NestedBasePrefabsToExport.Add((resolvedGo, guid, prefabSafeName, null));
            }
            return true;
        }

        state.RecordAssetPartial(
            "TerrainData",
            string.IsNullOrWhiteSpace(terrainData.m_Name) ? safeTerrainName : terrainData.m_Name,
            terrainData.assetsFile?.fileName,
            terrainData.m_PathID,
            "TerrainPrototypePrefabUnresolved",
            fieldLabel,
            $"TerrainData '{safeTerrainName}' references stripped or missing prefab on '{fieldLabel}' (fileID={prefabPtr.m_FileID}, pathID={prefabPtr.m_PathID}).");
        return false;
    }

    private static void WriteTerrainHolesLodHexStreaming(
        StreamWriter sw,
        byte[]? holes,
        int holesSide,
        int levels,
        CancellationToken cancellationToken)
    {
        // Stream Unity Heightmap v5 patch-quadtree m_HolesLOD:
        // finest level has (1 << levels)^2 patches (each covering 16x16 cells), downsampled to 1x1 root -> (4^(levels+1) - 1) / 3 bytes.
        if (holes == null || holes.Length == 0 || holesSide < 1 || (long)holesSide * holesSide > holes.Length)
        {
            sw.WriteLine(" ");
            return;
        }

        sw.Write(' ');
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        int firstLodSide = 1 << Math.Clamp(levels, 0, 10);
        int patchCells = Math.Max(1, holesSide / firstLodSide);
        int curLen = checked(firstLodSide * firstLodSide);
        byte[] curBuf = pool.Rent(curLen);
        byte[]? nextBuf = null;
        Span<char> hexBuf = stackalloc char[TerrainHexChunkBytes * 2];
        var hex = LowerHexDigits;

        try
        {
            // Finest patch level directly from source m_Holes (0 if entire patch is hole, 1 if any cell is solid).
            for (int py = 0; py < firstLodSide; py++)
            {
                if ((py & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                int yStart = py * patchCells;
                int yEnd = Math.Min(holesSide, yStart + patchCells);
                int dstRow = py * firstLodSide;
                for (int px = 0; px < firstLodSide; px++)
                {
                    int xStart = px * patchCells;
                    int xEnd = Math.Min(holesSide, xStart + patchCells);
                    byte anySolid = 0;
                    for (int y = yStart; y < yEnd && anySolid == 0; y++)
                    {
                        int rowOffset = y * holesSide;
                        for (int x = xStart; x < xEnd; x++)
                        {
                            if (holes[rowOffset + x] != 0)
                            {
                                anySolid = 1;
                                break;
                            }
                        }
                    }
                    curBuf[dstRow + px] = anySolid;
                }
            }

            int lodSide = firstLodSide;
            while (lodSide >= 1)
            {
                int count = lodSide * lodSide;
                for (int offset = 0; offset < count; offset += TerrainHexChunkBytes)
                {
                    if ((offset & 0x7FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                    int chunk = Math.Min(TerrainHexChunkBytes, count - offset);
                    int dst = 0;
                    for (int j = 0; j < chunk; j++)
                    {
                        byte b = curBuf[offset + j];
                        hexBuf[dst++] = hex[b >> 4];
                        hexBuf[dst++] = hex[b & 0xF];
                    }
                    sw.Write(hexBuf[..dst]);
                }

                if (lodSide == 1)
                {
                    break;
                }

                int nextSide = Math.Max(1, lodSide / 2);
                int nextCount = nextSide * nextSide;
                if (nextBuf == null || nextBuf.Length < nextCount)
                {
                    if (nextBuf != null) pool.Return(nextBuf);
                    nextBuf = pool.Rent(nextCount);
                }

                for (int y = 0; y < nextSide; y++)
                {
                    int r0 = (y * 2) * lodSide;
                    int r1 = Math.Min(lodSide - 1, y * 2 + 1) * lodSide;
                    int dstRow = y * nextSide;
                    for (int x = 0; x < nextSide; x++)
                    {
                        int sx0 = x * 2;
                        int sx1 = Math.Min(lodSide - 1, sx0 + 1);
                        nextBuf[dstRow + x] = (curBuf[r0 + sx0] | curBuf[r0 + sx1] | curBuf[r1 + sx0] | curBuf[r1 + sx1]) != 0
                            ? (byte)1
                            : (byte)0;
                    }
                }

                (curBuf, nextBuf) = (nextBuf, curBuf);
                lodSide = nextSide;
            }
        }
        finally
        {
            pool.Return(curBuf);
            if (nextBuf != null) pool.Return(nextBuf);
        }

        sw.WriteLine();
    }

    private static void WriteTreePrototypePrefabRef(
        StreamWriter sw,
        SerializedFile? ownerFile,
        PPtr<GameObject>? prefabPtr,
        ExportState state,
        string? fallbackPlaceholderGuid = null)
    {
        if (prefabPtr != null && !prefabPtr.IsNull)
        {
            if (TryLookupLocalFileId(ownerFile, prefabPtr.m_FileID, prefabPtr.m_PathID, state, out long localId))
            {
                sw.Write("{fileID: ");
                WriteInvariant(sw, localId);
                sw.Write('}');
                return;
            }

            var sfName = ResolvePPtrFileName(ownerFile, prefabPtr.m_FileID);
            if (state.PrefabAssetGuidsByKey.TryGetValue((sfName, prefabPtr.m_PathID), out var prefabGuid))
            {
                // TreePrototype.prefab and DetailPrototype.prototype are PPtr<GameObject>, targeting the prefab root GameObject (fileID 1000).
                sw.Write("{fileID: 1000, guid: ");
                sw.Write(prefabGuid);
                sw.Write(", type: 3}");
                return;
            }
        }

        if (!string.IsNullOrEmpty(fallbackPlaceholderGuid))
        {
            sw.Write("{fileID: 1000, guid: ");
            sw.Write(fallbackPlaceholderGuid);
            sw.Write(", type: 3}");
            return;
        }

        sw.Write("{fileID: 0}");
    }

    private static Vector3 ComputeTerrainWorldPosition(Terrain terrain)
    {
        if (terrain.m_GameObject == null || !terrain.m_GameObject.TryGet(out var go) || go == null)
        {
            return Vector3.Zero;
        }

        var tr = go.m_Transform;
        if (tr == null)
        {
            return Vector3.Zero;
        }

        var total = tr.m_LocalPosition;
        var visited = new HashSet<Transform>(ReferenceEqualityComparer.Instance) { tr };
        var current = tr;
        int depth = 0;
        while (depth++ < 64 && current.m_Father != null && !current.m_Father.IsNull
            && current.m_Father.TryGet(out var parent) && parent != null && visited.Add(parent))
        {
            total = new Vector3(
                total.X + parent.m_LocalPosition.X,
                total.Y + parent.m_LocalPosition.Y,
                total.Z + parent.m_LocalPosition.Z);
            current = parent;
        }

        return total;
    }

    private static void ComputeNativeTerrainNeighbors(ExportState state)
    {
        var terrains = state.NativeTerrainAssets;
        if (terrains.Count < 2)
        {
            return;
        }

        for (int i = 0; i < terrains.Count; i++)
        {
            var a = terrains[i];
            if (!a.TerrainData.HasValidHeightmap) continue;
            var aSize = a.TerrainData.m_Heightmap.TerrainSize;
            float tolX = MathF.Max(0.5f, aSize.X * 0.02f);
            float tolZ = MathF.Max(0.5f, aSize.Z * 0.02f);

            for (int j = 0; j < terrains.Count; j++)
            {
                if (i == j) continue;
                var b = terrains[j];
                if (!b.TerrainData.HasValidHeightmap) continue;

                bool compatibleGroup = a.Terrain.m_GroupingID == b.Terrain.m_GroupingID
                    || (a.Terrain.m_AllowAutoConnect && b.Terrain.m_AllowAutoConnect);
                if (!compatibleGroup) continue;

                var bSize = b.TerrainData.m_Heightmap.TerrainSize;
                float dx = b.WorldPosition.X - a.WorldPosition.X;
                float dz = b.WorldPosition.Z - a.WorldPosition.Z;

                if (a.RightNeighborName == null && MathF.Abs(dx - aSize.X) <= tolX && MathF.Abs(dz) <= tolZ)
                {
                    a.RightNeighborName = b.OwnerGameObjectName;
                }
                else if (a.LeftNeighborName == null && MathF.Abs(dx + bSize.X) <= MathF.Max(tolX, bSize.X * 0.02f) && MathF.Abs(dz) <= tolZ)
                {
                    a.LeftNeighborName = b.OwnerGameObjectName;
                }
                else if (a.TopNeighborName == null && MathF.Abs(dz - aSize.Z) <= tolZ && MathF.Abs(dx) <= tolX)
                {
                    a.TopNeighborName = b.OwnerGameObjectName;
                }
                else if (a.BottomNeighborName == null && MathF.Abs(dz + bSize.Z) <= MathF.Max(tolZ, bSize.Z * 0.02f) && MathF.Abs(dx) <= tolX)
                {
                    a.BottomNeighborName = b.OwnerGameObjectName;
                }
            }
        }
    }

    private static void WritePlaceholderTreePrefabFile(string prefabPath, string prefabName)
    {
        using var fs = new FileStream(prefabPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!1 &1000");
        sw.WriteLine("GameObject:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  serializedVersion: 6");
        sw.WriteLine("  m_Component:");
        sw.WriteLine("  - component: {fileID: 1001}");
        sw.WriteLine("  - component: {fileID: 1002}");
        sw.WriteLine("  - component: {fileID: 1003}");
        sw.WriteLine("  m_Layer: 0");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, prefabName);
        sw.WriteLine();
        sw.WriteLine("  m_TagString: Untagged");
        sw.WriteLine("  m_Icon: {fileID: 0}");
        sw.WriteLine("  m_NavMeshLayer: 0");
        sw.WriteLine("  m_StaticEditorFlags: 0");
        sw.WriteLine("  m_IsActive: 1");
        sw.WriteLine("--- !u!4 &1001");
        sw.WriteLine("Transform:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 1000}");
        sw.WriteLine("  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}");
        sw.WriteLine("  m_LocalPosition: {x: 0, y: 0, z: 0}");
        sw.WriteLine("  m_LocalScale: {x: 1, y: 1, z: 1}");
        sw.WriteLine("  m_Children: []");
        sw.WriteLine("  m_Father: {fileID: 0}");
        sw.WriteLine("  m_RootOrder: 0");
        sw.WriteLine("--- !u!33 &1002");
        sw.WriteLine("MeshFilter:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 1000}");
        sw.WriteLine("  m_Mesh: {fileID: 10202, guid: 0000000000000000e000000000000000, type: 0}");
        sw.WriteLine("--- !u!23 &1003");
        sw.WriteLine("MeshRenderer:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 1000}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_CastShadows: 1");
        sw.WriteLine("  m_ReceiveShadows: 1");
        sw.WriteLine("  m_DynamicOccludee: 1");
        sw.WriteLine("  m_MotionVectors: 1");
        sw.WriteLine("  m_LightProbeUsage: 1");
        sw.WriteLine("  m_ReflectionProbeUsage: 1");
        sw.WriteLine("  m_RenderingLayerMask: 1");
        sw.WriteLine("  m_RendererPriority: 0");
        sw.WriteLine("  m_Materials:");
        sw.WriteLine("  - {fileID: 10303, guid: 0000000000000000f000000000000000, type: 0}");
        sw.WriteLine("  m_SortingLayerID: 0");
        sw.WriteLine("  m_SortingLayer: 0");
        sw.WriteLine("  m_SortingOrder: 0");
    }

    private static void TryWriteTerrainNeighborLinkerScript(ExportState state, string assetsDir)
    {
        var linked = new List<ExportedNativeTerrainAsset>();
        for (int i = 0; i < state.NativeTerrainAssets.Count; i++)
        {
            var t = state.NativeTerrainAssets[i];
            if (t.Exported && (t.LeftNeighborName != null || t.TopNeighborName != null || t.RightNeighborName != null || t.BottomNeighborName != null))
            {
                linked.Add(t);
            }
        }

        if (linked.Count == 0)
        {
            return;
        }

        var editorDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Editor"));
        var editorMeta = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(assetsDir, "Editor.meta"));
        if (!File.Exists(editorMeta))
        {
            WriteFolderMeta(state.RootDirWithSep, editorMeta, "Editor");
        }

        var scriptPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(editorDir, "TerrainNeighborLinker.cs"));
        var scriptMeta = EnsureConfinedPath(state.RootDirWithSep, scriptPath + ".meta");
        var scriptGuid = ComputeUnityAssetGuid("editor-script", "TerrainNeighborLinker", 1, "TerrainNeighborLinker");

        using (var fs = new FileStream(scriptPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize))
        using (var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" })
        {
            sw.WriteLine("using System.Collections.Generic;");
            sw.WriteLine("using UnityEditor;");
            sw.WriteLine("using UnityEngine;");
            sw.WriteLine();
            sw.WriteLine("public static class TerrainNeighborLinker");
            sw.WriteLine("{");
            sw.WriteLine("    private readonly struct NeighborSpec");
            sw.WriteLine("    {");
            sw.WriteLine("        public readonly string Tile;");
            sw.WriteLine("        public readonly string Left;");
            sw.WriteLine("        public readonly string Top;");
            sw.WriteLine("        public readonly string Right;");
            sw.WriteLine("        public readonly string Bottom;");
            sw.WriteLine("        public NeighborSpec(string tile, string left, string top, string right, string bottom)");
            sw.WriteLine("        {");
            sw.WriteLine("            Tile = tile;");
            sw.WriteLine("            Left = left;");
            sw.WriteLine("            Top = top;");
            sw.WriteLine("            Right = right;");
            sw.WriteLine("            Bottom = bottom;");
            sw.WriteLine("        }");
            sw.WriteLine("    }");
            sw.WriteLine();
            sw.WriteLine("    [MenuItem(\"AssetStudio/Link Terrain Neighbors\")]");
            sw.WriteLine("    private static void LinkAllTerrainNeighborsMenu()");
            sw.WriteLine("    {");
            sw.WriteLine("        LinkAllTerrainNeighbors();");
            sw.WriteLine("    }");
            sw.WriteLine();
            sw.WriteLine("    public static int LinkAllTerrainNeighbors()");
            sw.WriteLine("    {");
            sw.WriteLine("        var specs = new NeighborSpec[]");
            sw.WriteLine("        {");
            for (int i = 0; i < linked.Count; i++)
            {
                var t = linked[i];
                sw.Write("            new NeighborSpec(");
                WriteCSharpStringLiteral(sw, t.OwnerGameObjectName);
                sw.Write(", ");
                WriteCSharpStringLiteral(sw, t.LeftNeighborName ?? string.Empty);
                sw.Write(", ");
                WriteCSharpStringLiteral(sw, t.TopNeighborName ?? string.Empty);
                sw.Write(", ");
                WriteCSharpStringLiteral(sw, t.RightNeighborName ?? string.Empty);
                sw.Write(", ");
                WriteCSharpStringLiteral(sw, t.BottomNeighborName ?? string.Empty);
                sw.WriteLine(i + 1 < linked.Count ? ")," : ")");
            }
            sw.WriteLine("        };");
            sw.WriteLine();
            sw.WriteLine("        var terrains = Terrain.activeTerrains;");
            sw.WriteLine("        var byName = new Dictionary<string, Terrain>(terrains.Length);");
            sw.WriteLine("        for (int i = 0; i < terrains.Length; i++)");
            sw.WriteLine("        {");
            sw.WriteLine("            if (terrains[i] != null && !byName.ContainsKey(terrains[i].gameObject.name))");
            sw.WriteLine("                byName[terrains[i].gameObject.name] = terrains[i];");
            sw.WriteLine("        }");
            sw.WriteLine();
            sw.WriteLine("        int linkedCount = 0;");
            sw.WriteLine("        for (int i = 0; i < specs.Length; i++)");
            sw.WriteLine("        {");
            sw.WriteLine("            var s = specs[i];");
            sw.WriteLine("            if (!byName.TryGetValue(s.Tile, out var tile) || tile == null) continue;");
            sw.WriteLine("            byName.TryGetValue(s.Left, out var left);");
            sw.WriteLine("            byName.TryGetValue(s.Top, out var top);");
            sw.WriteLine("            byName.TryGetValue(s.Right, out var right);");
            sw.WriteLine("            byName.TryGetValue(s.Bottom, out var bottom);");
            sw.WriteLine("            tile.SetNeighbors(left, top, right, bottom);");
            sw.WriteLine("            linkedCount++;");
            sw.WriteLine("        }");
            sw.WriteLine("        return linkedCount;");
            sw.WriteLine("    }");
            sw.WriteLine("}");
        }

        using (var fs = new FileStream(scriptMeta, FileMode.Create, FileAccess.Write, FileShare.None, 4096))
        using (var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" })
        {
            sw.WriteLine("fileFormatVersion: 2");
            sw.Write("guid: ");
            sw.WriteLine(scriptGuid);
            sw.WriteLine("MonoImporter:");
            sw.WriteLine("  externalObjects: {}");
            sw.WriteLine("  serializedVersion: 2");
            sw.WriteLine("  defaultReferences: []");
            sw.WriteLine("  executionOrder: 0");
            sw.WriteLine("  icon: {instanceID: 0}");
            sw.WriteLine("  userData: ");
            sw.WriteLine("  assetBundleName: ");
            sw.WriteLine("  assetBundleVariant: ");
        }
    }

    private static void WriteCSharpStringLiteral(StreamWriter sw, string value)
    {
        sw.Write('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '\\': sw.Write("\\\\"); break;
                case '"': sw.Write("\\\""); break;
                case '\r': sw.Write("\\r"); break;
                case '\n': sw.Write("\\n"); break;
                case '\t': sw.Write("\\t"); break;
                default: sw.Write(c); break;
            }
        }
        sw.Write('"');
    }

    private static int ComputeHeightmapLevels(int resolution)
    {
        // Unity Heightmap v5 stores quadtree patch levels where (16 << m_Levels) + 1 == resolution (e.g. 33 -> 1, 65 -> 2, 513 -> 5).
        int patches = Math.Max(1, (resolution - 1) / 16);
        int levels = 0;
        while ((1 << levels) < patches && levels < 12)
        {
            levels++;
        }
        return levels;
    }

    private static void WriteTexture2DAssetRefLine(StreamWriter sw, string prefix, ExportedTextureAsset? tex)
    {
        sw.Write(prefix);
        if (tex != null && tex.Exported)
        {
            sw.Write("{fileID: 2800000, guid: ");
            sw.Write(tex.Guid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
    }

    private static void WriteVector4Line(StreamWriter sw, string prefix, Vector4 v)
    {
        sw.Write(prefix);
        sw.Write("{x: "); WriteFloat(sw, v.X);
        sw.Write(", y: "); WriteFloat(sw, v.Y);
        sw.Write(", z: "); WriteFloat(sw, v.Z);
        sw.Write(", w: "); WriteFloat(sw, v.W);
        sw.WriteLine("}");
    }

    private static void WriteNativeAssetMetaFile(string metaPath, string guid, long mainObjectFileId)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("NativeFormatImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.Write("  mainObjectFileID: ");
        WriteInvariant(sw, mainObjectFileId);
        sw.WriteLine();
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    // Native Unity Scene YAML Writers: Terrain (218) & TerrainCollider (154)

    private static void WriteNativeTerrainComponentYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var terrain = (Terrain)comp.SourceObject!;
        var nativeTerrain = comp.ResolvedNativeTerrain;

        sw.Write("--- !u!218 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("Terrain:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(terrain.Enabled ? "1" : "0");
        sw.WriteLine("  serializedVersion: 6");
        sw.Write("  m_TerrainData: ");
        if (nativeTerrain != null && nativeTerrain.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, TerrainDataMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(nativeTerrain.TerrainDataGuid);
            sw.WriteLine(", type: 2}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
        sw.Write("  m_TreeDistance: "); WriteFloat(sw, terrain.m_TreeDistance, 5000f); sw.WriteLine();
        sw.Write("  m_TreeBillboardDistance: "); WriteFloat(sw, terrain.m_TreeBillboardDistance, 50f); sw.WriteLine();
        sw.Write("  m_TreeCrossFadeLength: "); WriteFloat(sw, terrain.m_TreeCrossFadeLength, 5f); sw.WriteLine();
        sw.Write("  m_TreeMaximumFullLODCount: "); WriteInvariant(sw, terrain.m_TreeMaximumFullLODCount); sw.WriteLine();
        sw.Write("  m_DetailObjectDistance: "); WriteFloat(sw, terrain.m_DetailObjectDistance, 80f); sw.WriteLine();
        sw.Write("  m_DetailObjectDensity: "); WriteFloat(sw, terrain.m_DetailObjectDensity, 1f); sw.WriteLine();
        sw.Write("  m_HeightmapPixelError: "); WriteFloat(sw, terrain.m_HeightmapPixelError, 5f); sw.WriteLine();
        sw.Write("  m_SplatMapDistance: "); WriteFloat(sw, terrain.m_SplatMapDistance, 1000f); sw.WriteLine();
        if (terrain.m_HeightmapMinimumLODSimplification != 0)
        {
            sw.Write("  m_HeightmapMinimumLODSimplification: "); WriteInvariant(sw, terrain.m_HeightmapMinimumLODSimplification); sw.WriteLine();
        }
        sw.Write("  m_HeightmapMaximumLOD: "); WriteInvariant(sw, terrain.m_HeightmapMaximumLOD); sw.WriteLine();
        sw.Write("  m_ShadowCastingMode: "); WriteInvariant(sw, Math.Clamp(terrain.m_ShadowCastingMode, 0, 3)); sw.WriteLine();
        sw.Write("  m_DrawHeightmap: "); sw.WriteLine(terrain.m_DrawHeightmap ? "1" : "0");
        sw.Write("  m_DrawInstanced: "); sw.WriteLine(terrain.m_DrawInstanced ? "1" : "0");
        sw.Write("  m_DrawTreesAndFoliage: "); sw.WriteLine(terrain.m_DrawTreesAndFoliage ? "1" : "0");
        if (terrain.m_StaticShadowCaster)
        {
            sw.WriteLine("  m_StaticShadowCaster: 1");
        }
        if (terrain.m_IgnoreQualitySettings)
        {
            sw.WriteLine("  m_IgnoreQualitySettings: 1");
        }
        sw.Write("  m_ReflectionProbeUsage: "); WriteInvariant(sw, terrain.m_ReflectionProbeUsage); sw.WriteLine();
        sw.Write("  m_MaterialTemplate: ");
        if (nativeTerrain?.MaterialTemplate != null && nativeTerrain.MaterialTemplate.Exported)
        {
            sw.Write("{fileID: 2100000, guid: ");
            sw.Write(nativeTerrain.MaterialTemplate.Guid);
            sw.WriteLine(", type: 2}");
        }
        else
        {
            sw.WriteLine("{fileID: 10652, guid: 0000000000000000f000000000000000, type: 0}");
        }
        sw.Write("  m_LightmapIndex: "); WriteInvariant(sw, terrain.m_LightmapIndex); sw.WriteLine();
        sw.Write("  m_LightmapIndexDynamic: "); WriteInvariant(sw, terrain.m_LightmapIndexDynamic); sw.WriteLine();
        WriteVector4Line(sw, "  m_LightmapTilingOffset: ", terrain.m_LightmapTilingOffset);
        WriteVector4Line(sw, "  m_LightmapTilingOffsetDynamic: ", terrain.m_LightmapTilingOffsetDynamic);
        sw.WriteLine("  m_ExplicitProbeSetHash:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    Hash: 00000000000000000000000000000000");
        sw.Write("  m_BakeLightProbesForTrees: "); sw.WriteLine(terrain.m_BakeLightProbesForTrees ? "1" : "0");
        sw.Write("  m_PreserveTreePrototypeLayers: "); sw.WriteLine(terrain.m_PreserveTreePrototypeLayers ? "1" : "0");
        sw.WriteLine("  m_DeringLightProbesForTrees: 1");
        sw.WriteLine("  m_ReceiveGI: 1");
        sw.WriteLine("  m_ScaleInLightmap: 0.0256");
        sw.WriteLine("  m_LightmapParameters: {fileID: 0}");
        sw.Write("  m_GroupingID: "); WriteInvariant(sw, terrain.m_GroupingID); sw.WriteLine();
        sw.Write("  m_RenderingLayerMask: "); WriteInvariant(sw, terrain.m_RenderingLayerMask == 0 ? 1u : terrain.m_RenderingLayerMask); sw.WriteLine();
        sw.Write("  m_AllowAutoConnect: "); sw.WriteLine(terrain.m_AllowAutoConnect ? "1" : "0");
    }

    private static void WriteTerrainColliderYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: comp.OwnerGameObjectName);
        bool enabled = fields == null || ReadBoolField(fields, "m_Enabled", true);
        bool enableTreeColliders = fields == null || ReadBoolField(fields, "m_EnableTreeColliders", true);

        // Link to exported native TerrainData GUID if present on this component or same GameObject.
        string? terrainDataGuid = comp.ResolvedNativeTerrain is { Exported: true } nt ? nt.TerrainDataGuid : null;
        if (terrainDataGuid == null && fields != null && fields["m_TerrainData"] is IDictionary tdDict
            && TryReadPPtrPair(tdDict, out int tdFileId, out long tdPathId) && tdPathId != 0)
        {
            var tdSfName = ResolvePPtrFileName(obj.assetsFile, tdFileId);
            if (state.NativeTerrainsByKey.TryGetValue((tdSfName, tdPathId), out var byKey) && byKey.Exported)
            {
                terrainDataGuid = byKey.TerrainDataGuid;
            }
        }

        sw.Write("--- !u!154 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("TerrainCollider:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.WriteLine("  m_Material: {fileID: 0}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(enabled ? "1" : "0");
        sw.Write("  m_TerrainData: ");
        if (!string.IsNullOrEmpty(terrainDataGuid))
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, TerrainDataMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(terrainDataGuid);
            sw.WriteLine(", type: 2}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
        sw.Write("  m_EnableTreeColliders: ");
        sw.WriteLine(enableTreeColliders ? "1" : "0");
    }
}
