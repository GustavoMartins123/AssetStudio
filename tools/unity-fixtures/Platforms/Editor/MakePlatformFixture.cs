using System;
using System.IO;
using UnityEditor;
using UnityEngine;

public static class MakePlatformFixture
{
    const string Root = "Assets/Fixture";

    static void SetIosTextureFormat(string name, TextureImporterFormat format, bool uncompressed)
    {
        var path = $"{Root}/Textures/{name}.png";
        var importer = AssetImporter.GetAtPath(path) as TextureImporter;
        if (importer == null)
            throw new InvalidOperationException($"Missing TextureImporter at {path}. Run MakeAllFixture.Build first.");

        var settings = new TextureImporterPlatformSettings
        {
            name = "iPhone",
            overridden = true,
            format = format,
            maxTextureSize = 2048,
            textureCompression = uncompressed
                ? TextureImporterCompression.Uncompressed
                : TextureImporterCompression.Compressed,
        };
        importer.SetPlatformTextureSettings(settings);
        importer.SaveAndReimport();
    }

    public static void ConfigureIosAndBuild()
    {
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.iOS)
            throw new InvalidOperationException($"ConfigureIosAndBuild expects activeBuildTarget iOS, got {EditorUserBuildSettings.activeBuildTarget}.");

        SetIosTextureFormat("tex_dxt1", TextureImporterFormat.PVRTC_RGBA4, false);
        SetIosTextureFormat("tex_dxt5", TextureImporterFormat.ASTC_4x4, false);
        SetIosTextureFormat("tex_bc7", TextureImporterFormat.ASTC_6x6, false);
        SetIosTextureFormat("tex_rgba32", TextureImporterFormat.RGBA32, true);
        SetIosTextureFormat("tex_mips", TextureImporterFormat.RGBA32, true);
        SetIosTextureFormat("tex_npot", TextureImporterFormat.RGBA32, true);

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        var outDir = $"Out/{BuildTarget.iOS}/lz4";
        Directory.CreateDirectory(outDir);
        var manifest = BuildPipeline.BuildAssetBundles(
            outDir,
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle,
            BuildTarget.iOS);
        if (manifest == null)
            throw new InvalidOperationException("BuildPipeline.BuildAssetBundles returned null for iOS.");

        Debug.Log("FIXTURE_IOS_DONE " + Application.unityVersion);
    }
}
