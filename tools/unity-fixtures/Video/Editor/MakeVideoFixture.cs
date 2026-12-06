using System;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Video;
using Debug = UnityEngine.Debug;

public static class MakeVideoFixture
{
    const string Bundle = "video";
    const string Root = "Assets/Video";
    const string SourceFileName = "FixtureVideo.webm";
    const string AssetFileName = "fixture_video.webm";
    const uint ExpectedWidth = 32;
    const uint ExpectedHeight = 32;

    static void EnsureSourceVideo(string truthPath)
    {
        if (File.Exists(SourceFileName))
        {
            File.Copy(SourceFileName, truthPath, true);
            return;
        }

        // Synthesize a deterministic 32x32 0.2s 30fps procedural VP8 WebM if ffmpeg is on PATH.
        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = "-y -f lavfi -i testsrc2=size=32x32:rate=30:duration=0.2 -c:v libvpx -g 1 -b:v 64k -pix_fmt yuv420p -flags +bitexact -fflags +bitexact \"" + Path.GetFullPath(truthPath) + "\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        try
        {
            using (var proc = Process.Start(psi))
            {
                if (proc == null)
                    throw new InvalidOperationException("Failed to start ffmpeg.");
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode != 0 || !File.Exists(truthPath))
                    throw new InvalidOperationException("ffmpeg failed (" + proc.ExitCode + "): " + stderr);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Missing " + SourceFileName + " in project root and ffmpeg is unavailable to synthesize it.", ex);
        }
    }

    public static void Build()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory("Truth");

        var truthPath = "Truth/" + AssetFileName;
        var assetPath = Root + "/" + AssetFileName;
        EnsureSourceVideo(truthPath);
        File.Copy(truthPath, assetPath, true);

        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        var imp = (VideoClipImporter)AssetImporter.GetAtPath(assetPath);
        if (imp == null)
            throw new InvalidOperationException("Missing VideoClipImporter for " + assetPath);

        imp.importAudio = false;
        imp.keepAlpha = false;
        var defaultSettings = imp.defaultTargetSettings;
        defaultSettings.enableTranscoding = false;
        imp.defaultTargetSettings = defaultSettings;
        imp.ClearTargetSettings("Standalone");
        imp.assetBundleName = Bundle;
        imp.SaveAndReimport();

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        var clip = AssetDatabase.LoadAssetAtPath<VideoClip>(assetPath);
        if (clip == null)
            throw new InvalidOperationException("Unity failed to import VideoClip at " + assetPath);
        if (clip.width != ExpectedWidth || clip.height != ExpectedHeight || clip.frameCount == 0)
        {
            throw new InvalidOperationException(string.Format(
                "Unexpected imported VideoClip metadata: width={0} height={1} frames={2} fps={3} length={4}",
                clip.width, clip.height, clip.frameCount, clip.frameRate, clip.length));
        }

        long sourceSize = new FileInfo(truthPath).Length;
        Debug.Log(string.Format(
            "FIXTURE_VIDEO_PREPARED {0} bytes={1} width={2} height={3} frames={4} fps={5} length={6} orig={7}",
            Application.unityVersion, sourceSize, clip.width, clip.height, clip.frameCount, clip.frameRate, clip.length, clip.originalPath));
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
            throw new InvalidOperationException("BuildAssetBundles returned null for " + target);
        Debug.Log("FIXTURE_VIDEO_DONE " + outDir + " " + Application.unityVersion);
    }
}
