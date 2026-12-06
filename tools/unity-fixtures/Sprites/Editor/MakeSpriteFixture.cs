using System.IO;
using UnityEditor;
#if UNITY_2017_1_OR_NEWER
using UnityEditor.U2D;
#endif
using UnityEngine;
#if UNITY_2017_1_OR_NEWER
using UnityEngine.U2D;
#endif

public static class MakeSpriteFixture
{
    struct ShapeSpec
    {
        public readonly string Name;
        public readonly int W;
        public readonly int H;

        public ShapeSpec(string name, int w, int h)
        {
            Name = name;
            W = w;
            H = h;
        }
    }

    static readonly ShapeSpec[] Shapes =
    {
        new ShapeSpec("wide_a", 96, 20), new ShapeSpec("tall_b", 20, 96), new ShapeSpec("wide_c", 72, 18), new ShapeSpec("tall_d", 18, 72),
        new ShapeSpec("box_e", 40, 28), new ShapeSpec("box_f", 28, 40), new ShapeSpec("wide_g", 120, 14), new ShapeSpec("tall_h", 14, 120),
        new ShapeSpec("ring_i", 48, 48), new ShapeSpec("ell_j", 50, 34), new ShapeSpec("ell_k", 34, 50), new ShapeSpec("bar_l", 88, 24)
    };

    static Color32 PixelFor(int i, int x, int y, int w, int h)
    {
        byte r = (byte)(x * 255 / Mathf.Max(1, w - 1));
        byte g = (byte)(y * 255 / Mathf.Max(1, h - 1));
        byte b = (byte)(40 + i * 17);
        byte a = (byte)(80 + (x + y) * 175 / Mathf.Max(1, w + h - 2));
        bool notch = x > w * 2 / 3 && y < h / 3;
        if (notch) a = 0;
        if (x < 4 && y > h - 5) { r = 255; g = 255; b = 255; a = 255; }
        if (i % 3 == 0 && (x - w / 2) * (x - w / 2) + (y - h / 2) * (y - h / 2) < (Mathf.Min(w, h) / 4) * (Mathf.Min(w, h) / 4)) a = 0;
        return new Color32(r, g, b, a);
    }

    public static void Build()
    {
#if UNITY_2017_1_OR_NEWER
        EditorSettings.spritePackerMode = SpritePackerMode.AlwaysOnAtlas;
#else
        EditorSettings.spritePackerMode = SpritePackerMode.AlwaysOn;
#endif
        Directory.CreateDirectory("Assets/Sprites");
        Directory.CreateDirectory("SourcePng");
        for (int i = 0; i < Shapes.Length; i++)
        {
            var shape = Shapes[i];
            int w = shape.W;
            int h = shape.H;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = PixelFor(i, x, y, w, h);
            tex.SetPixels32(px);
            tex.Apply();
            var png = tex.EncodeToPNG();
            File.WriteAllBytes(string.Format("Assets/Sprites/{0}.png", shape.Name), png);
            File.WriteAllBytes(string.Format("SourcePng/{0}.png", shape.Name), png);
        }
        AssetDatabase.Refresh();

        for (int i = 0; i < Shapes.Length; i++)
        {
            var path = string.Format("Assets/Sprites/{0}.png", Shapes[i].Name);
            var imp = (TextureImporter)AssetImporter.GetAtPath(path);
            imp.textureType = TextureImporterType.Sprite;
            imp.spriteImportMode = SpriteImportMode.Single;
#if !UNITY_2017_1_OR_NEWER
            imp.spritePackingTag = "FixtureAtlas";
#endif
            var settings = new TextureImporterSettings();
            imp.ReadTextureSettings(settings);
            settings.spriteMeshType = SpriteMeshType.Tight;
            settings.spriteAlignment = (int)SpriteAlignment.Center;
            imp.SetTextureSettings(settings);
            imp.alphaIsTransparency = true;
            imp.mipmapEnabled = false;
            imp.filterMode = FilterMode.Point;
            imp.textureCompression = TextureImporterCompression.Uncompressed;
            imp.npotScale = TextureImporterNPOTScale.None;
            imp.isReadable = true;
            imp.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "DefaultTexturePlatform", format = TextureImporterFormat.RGBA32, textureCompression = TextureImporterCompression.Uncompressed, maxTextureSize = 1024 });
#if !UNITY_2017_1_OR_NEWER
            imp.SetPlatformTextureSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = TextureImporterFormat.RGBA32, textureCompression = TextureImporterCompression.Uncompressed, maxTextureSize = 1024 });
#endif
            imp.assetBundleName = "sprites";
            imp.SaveAndReimport();
        }

#if UNITY_2017_1_OR_NEWER
        var atlas = new SpriteAtlas();
        var packing = new SpriteAtlasPackingSettings
        {
            blockOffset = 1,
            padding = 2,
            enableRotation = true,
            enableTightPacking = true,
#if UNITY_2021_2_OR_NEWER
            enableAlphaDilation = false,
#endif
        };
        atlas.SetPackingSettings(packing);
        atlas.SetTextureSettings(new SpriteAtlasTextureSettings { readable = true, generateMipMaps = false, sRGB = true, filterMode = FilterMode.Point });
        var def = atlas.GetPlatformSettings("DefaultTexturePlatform");
        def.format = TextureImporterFormat.RGBA32;
        def.textureCompression = TextureImporterCompression.Uncompressed;
        def.maxTextureSize = 1024;
        atlas.SetPlatformSettings(def);
        atlas.SetPlatformSettings(new TextureImporterPlatformSettings { name = "Standalone", overridden = true, format = TextureImporterFormat.RGBA32, maxTextureSize = 1024 });
        atlas.SetPlatformSettings(new TextureImporterPlatformSettings { name = "Android", overridden = true, format = TextureImporterFormat.ETC_RGB4, allowsAlphaSplitting = true, maxTextureSize = 1024 });
        atlas.Add(new Object[] { AssetDatabase.LoadAssetAtPath<Object>("Assets/Sprites") });
        AssetDatabase.CreateAsset(atlas, "Assets/FixtureAtlas.spriteatlas");
        AssetImporter.GetAtPath("Assets/FixtureAtlas.spriteatlas").assetBundleName = "sprites";
#else
        var holder = new GameObject("FixtureSpriteHolder");
        var sr = holder.AddComponent<SpriteRenderer>();
        sr.sprite = AssetDatabase.LoadAssetAtPath<Sprite>("Assets/Sprites/wide_a.png");
        PrefabUtility.CreatePrefab("Assets/Sprites/FixtureSpriteHolder.prefab", holder);
        Object.DestroyImmediate(holder);
        AssetImporter.GetAtPath("Assets/Sprites/FixtureSpriteHolder.prefab").assetBundleName = "sprites";
#endif
        AssetDatabase.SaveAssets();

        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        Debug.Log("FIXTURE_PREPARED");
    }

    public static void BuildBundles()
    {
        var target = EditorUserBuildSettings.activeBuildTarget;
#if !UNITY_2017_1_OR_NEWER
        UnityEditor.Sprites.Packer.RebuildAtlasCacheIfNeeded(target, true);
#endif
        var outDir = string.Format("Out/{0}", target);
        Directory.CreateDirectory(outDir);
        BuildPipeline.BuildAssetBundles(outDir, BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle, target);
        Debug.Log("FIXTURE_DONE " + outDir);
    }
}
