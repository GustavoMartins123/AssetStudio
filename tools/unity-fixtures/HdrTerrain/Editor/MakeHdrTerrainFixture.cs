using System;
using System.IO;
using UnityEditor;
using UnityEngine;

public static class MakeHdrTerrainFixture
{
    const string Bundle = "hdr-terrain";
    const string Root = "Assets/HdrTerrain";

    static void Tag(string path)
    {
        var imp = AssetImporter.GetAtPath(path);
        if (imp == null)
        {
            throw new InvalidOperationException("Missing AssetImporter for " + path);
        }
        imp.assetBundleName = Bundle;
    }

    static Texture2D MakeDiffusePng(string fileName, bool isGrass)
    {
        const int size = 16;
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        var px = new Color32[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (isGrass)
                {
                    byte r = (byte)(32 + x * 4);
                    byte g = (byte)(140 + y * 5);
                    byte b = (byte)(32 + ((x + y) & 15) * 2);
                    px[y * size + x] = new Color32(r, g, b, 255);
                }
                else
                {
                    byte v = (byte)(100 + ((x * 5 + y * 3) & 63));
                    px[y * size + x] = new Color32((byte)(v + 12), v, (byte)(v - 10), 255);
                }
            }
        }
        tex.SetPixels32(px);
        tex.Apply();
        var path = Root + "/" + fileName;
        File.WriteAllBytes(path, tex.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(tex);
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        var imp = (TextureImporter)AssetImporter.GetAtPath(path);
        imp.textureType = TextureImporterType.Default;
        imp.mipmapEnabled = false;
        imp.filterMode = FilterMode.Point;
        imp.npotScale = TextureImporterNPOTScale.None;
        imp.isReadable = true;
        imp.alphaIsTransparency = false;
        imp.SetPlatformTextureSettings(new TextureImporterPlatformSettings
        {
            name = "DefaultTexturePlatform",
            format = TextureImporterFormat.RGBA32,
            textureCompression = TextureImporterCompression.Uncompressed,
            maxTextureSize = 256
        });
        imp.SetPlatformTextureSettings(new TextureImporterPlatformSettings
        {
            name = "Standalone",
            overridden = true,
            format = TextureImporterFormat.RGBA32,
            textureCompression = TextureImporterCompression.Uncompressed,
            maxTextureSize = 256
        });
        imp.assetBundleName = Bundle;
        imp.SaveAndReimport();

        return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
    }

    public static void Build()
    {
        Directory.CreateDirectory(Root);

        // 1. RGBAHalf HDR texture (16x16, linear, exact binary16 values including > 1.0)
        //    r = x * 0.25f
        //    g = y * 0.125f
        //    b = (x < 4 && y > 11) ? 2.5f : 0.5f
        //    a = 1.0f
        var hdrHalf = new Texture2D(16, 16, TextureFormat.RGBAHalf, false, true);
        hdrHalf.name = "tex_hdr_half";
        hdrHalf.filterMode = FilterMode.Point;
        hdrHalf.wrapMode = TextureWrapMode.Clamp;
        var halfPixels = new Color[16 * 16];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                float r = x * 0.25f;
                float g = y * 0.125f;
                float b = (x < 4 && y > 11) ? 2.5f : 0.5f;
                halfPixels[y * 16 + x] = new Color(r, g, b, 1.0f);
            }
        }
        hdrHalf.SetPixels(halfPixels);
        hdrHalf.Apply(false, false);
        var hdrHalfPath = Root + "/tex_hdr_half.asset";
        AssetDatabase.CreateAsset(hdrHalf, hdrHalfPath);
        Tag(hdrHalfPath);

        // 2. RGBAFloat HDR texture (16x16, linear, exact float32 values including > 1.0)
        //    if (x < 4 && y > 11): (4.0f, 2.25f, 1.5f, 1.0f)
        //    else: (x * 0.125f, y * 0.0625f, 0.25f + (x + y) * 0.0625f, 1.0f)
        var hdrFloat = new Texture2D(16, 16, TextureFormat.RGBAFloat, false, true);
        hdrFloat.name = "tex_hdr_float";
        hdrFloat.filterMode = FilterMode.Point;
        hdrFloat.wrapMode = TextureWrapMode.Clamp;
        var floatPixels = new Color[16 * 16];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                if (x < 4 && y > 11)
                {
                    floatPixels[y * 16 + x] = new Color(4.0f, 2.25f, 1.5f, 1.0f);
                }
                else
                {
                    float r = x * 0.125f;
                    float g = y * 0.0625f;
                    float b = 0.25f + (x + y) * 0.0625f;
                    floatPixels[y * 16 + x] = new Color(r, g, b, 1.0f);
                }
            }
        }
        hdrFloat.SetPixels(floatPixels);
        hdrFloat.Apply(false, false);
        var hdrFloatPath = Root + "/tex_hdr_float.asset";
        AssetDatabase.CreateAsset(hdrFloat, hdrFloatPath);
        Tag(hdrFloatPath);

        // 3. Two TerrainLayer assets with 16x16 procedural RGBA32 diffuse textures
        var grassTex = MakeDiffusePng("tex_terrain_grass.png", true);
        var rockTex = MakeDiffusePng("tex_terrain_rock.png", false);

        var layerGrass = new TerrainLayer();
        layerGrass.name = "layer_grass";
        layerGrass.diffuseTexture = grassTex;
        layerGrass.tileSize = new Vector2(4f, 4f);
        layerGrass.tileOffset = Vector2.zero;
        layerGrass.specular = new Color(0.1f, 0.2f, 0.1f, 1f);
        layerGrass.metallic = 0.0f;
        layerGrass.smoothness = 0.2f;
        var layerGrassPath = Root + "/layer_grass.terrainlayer";
        AssetDatabase.CreateAsset(layerGrass, layerGrassPath);
        Tag(layerGrassPath);

        var layerRock = new TerrainLayer();
        layerRock.name = "layer_rock";
        layerRock.diffuseTexture = rockTex;
        layerRock.tileSize = new Vector2(8f, 8f);
        layerRock.tileOffset = new Vector2(1f, 0.5f);
        layerRock.specular = new Color(0.3f, 0.3f, 0.3f, 1f);
        layerRock.metallic = 0.1f;
        layerRock.smoothness = 0.4f;
        var layerRockPath = Root + "/layer_rock.terrainlayer";
        AssetDatabase.CreateAsset(layerRock, layerRockPath);
        Tag(layerRockPath);

        // 4. TerrainData (33x33 heightmap, size 32x10x32, 16x16 2-channel alphamap)
        var td = new TerrainData();
        td.name = "fixture_terrain_data";
        var tdPath = Root + "/fixture_terrain_data.asset";
        AssetDatabase.CreateAsset(td, tdPath);

        td.heightmapResolution = 33;
        td.size = new Vector3(32f, 10f, 32f);
        var heights = new float[33, 33];
        for (int y = 0; y < 33; y++)
        {
            for (int x = 0; x < 33; x++)
            {
                heights[y, x] = 0.1f + 0.6f * Mathf.Sin(Mathf.PI * x / 32f) * Mathf.Cos(Mathf.PI * (y - 16) / 32f);
            }
        }
        td.SetHeights(0, 0, heights);

        td.terrainLayers = new[] { layerGrass, layerRock };
        td.alphamapResolution = 16;
        td.baseMapResolution = 16;
        var alphamap = new float[16, 16, 2];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                float rock = (x + y) / 30f;
                alphamap[y, x, 0] = 1f - rock;
                alphamap[y, x, 1] = rock;
            }
        }
        td.SetAlphamaps(0, 0, alphamap);
        EditorUtility.SetDirty(td);
        Tag(tdPath);

        // 5. FixtureTerrain.prefab with Terrain + TerrainCollider
        var go = new GameObject("FixtureTerrain");
        var terrain = go.AddComponent<Terrain>();
        terrain.terrainData = td;
        var collider = go.AddComponent<TerrainCollider>();
        collider.terrainData = td;
        var prefabPath = Root + "/FixtureTerrain.prefab";
        PrefabUtility.SaveAsPrefabAsset(go, prefabPath);
        UnityEngine.Object.DestroyImmediate(go);
        Tag(prefabPath);

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        var pHalf = hdrHalf.GetPixel(0, 15);
        var pFloat = hdrFloat.GetPixel(0, 15);
        Debug.Log(string.Format(
            "FIXTURE_HDRTERRAIN_PREPARED {0} half(0,15)=({1},{2},{3},{4}) float(0,15)=({5},{6},{7},{8}) tdRes={9} tdCenterH={10} layers={11} alphaTex={12}",
            Application.unityVersion,
            pHalf.r, pHalf.g, pHalf.b, pHalf.a,
            pFloat.r, pFloat.g, pFloat.b, pFloat.a,
            td.heightmapResolution,
            td.GetHeight(16, 16),
            td.terrainLayers != null ? td.terrainLayers.Length : 0,
            td.alphamapTextures != null ? td.alphamapTextures.Length : 0));
    }

    public static void BuildBundles()
    {
        var target = EditorUserBuildSettings.activeBuildTarget;
        var outDir = "Out/" + target;
        Directory.CreateDirectory(outDir);
        var manifest = BuildPipeline.BuildAssetBundles(
            outDir,
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle,
            target);
        if (manifest == null)
        {
            throw new InvalidOperationException("BuildAssetBundles returned null for " + target);
        }
        Debug.Log("FIXTURE_HDRTERRAIN_DONE " + outDir + " " + Application.unityVersion);
    }
}
