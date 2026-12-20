using System;
using System.IO;
using System.Linq;
using Unity.Collections;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Run in an external Unity project with the StandaloneWindows64 Mono module.
public static class MeshStreamingFixture
{
    public static void Build()
    {
        string root = Path.GetFullPath("MeshProof");
        Directory.CreateDirectory(root);
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var names = new[] { "wave", "weighted", "readable" };
        var assets = names.Select(n => "Assets/" + n + ".asset").ToArray();
        for (int i = 0; i < names.Length; ++i)
        {
            var mesh = CreateMesh(names[i], i);
            AssetDatabase.CreateAsset(mesh, assets[i]);
            var go = new GameObject(names[i]);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>();
        }
        AssetDatabase.SaveAssets();
        EditorSceneManager.SaveScene(scene, "Assets/Proof.unity");
        var builds = new[] { new AssetBundleBuild { assetBundleName = "stream.bundle", assetNames = assets } };
        var manifest = BuildPipeline.BuildAssetBundles(root, builds,
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle
            | BuildAssetBundleOptions.StrictMode, BuildTarget.StandaloneWindows64);
        if (manifest == null) throw new InvalidDataException("Unity failed to build the reference bundle.");
        Debug.Log("STREAM_BUNDLE " + root);
        var report = BuildPipeline.BuildPlayer(new[] { "Assets/Proof.unity" },
            Path.Combine(root, "Player/Proof.exe"), BuildTarget.StandaloneWindows64, BuildOptions.StrictMode);
        if (report.summary.result != BuildResult.Succeeded) throw new InvalidDataException(report.summary.result.ToString());
        Debug.Log("STREAM_PLAYER " + report.summary.outputPath);
    }

    static Mesh CreateMesh(string name, int kind)
    {
        const int n = 33;
        var pos = new Vector3[n * n];
        var uv = new Vector2[pos.Length];
        var idx = new int[6 * (n - 1) * (n - 1)];
        int t = 0;
        for (int y = 0; y < n; ++y)
        for (int x = 0; x < n; ++x)
        {
            int v = y * n + x;
            uv[v] = new Vector2(x, y) / (n - 1);
            pos[v] = new Vector3(uv[v].x - .5f, .13f * Mathf.Cos(x * .29f) * Mathf.Sin(y * .24f), uv[v].y - .5f);
            if (x == 0 || y == 0) continue;
            idx[t++] = v - n - 1; idx[t++] = v - 1; idx[t++] = v;
            idx[t++] = v - n - 1; idx[t++] = v; idx[t++] = v - n;
        }
        var mesh = new Mesh { name = name };
        mesh.SetVertexBufferParams(pos.Length, new VertexAttributeDescriptor(VertexAttribute.Position),
            new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3, 1),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 2));
        mesh.SetVertexBufferData(pos, 0, 0, pos.Length, 0);
        mesh.SetVertexBufferData(uv, 0, 0, uv.Length, 2);
        mesh.triangles = idx;
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        if (kind == 1)
        {
            mesh.bindposes = Enumerable.Repeat(Matrix4x4.identity, 5).ToArray();
            var counts = new NativeArray<byte>(pos.Length, Allocator.Temp);
            var weights = new NativeArray<BoneWeight1>(pos.Length * 5, Allocator.Temp);
            for (int i = 0; i < pos.Length; ++i)
            {
                counts[i] = 5;
                for (int j = 0; j < 5; ++j)
                    weights[i * 5 + j] = new BoneWeight1 { boneIndex = j, weight = (5 - j) / 15f };
            }
            mesh.SetBoneWeights(counts, weights);
            counts.Dispose();
            weights.Dispose();
            mesh.AddBlendShapeFrame("Ripple", 100, pos.Select(p => new Vector3(0, p.y, 0)).ToArray(), null, null);
        }
        if (kind != 2)
        {
            var serialized = new SerializedObject(mesh);
            serialized.FindProperty("m_IsReadable").boolValue = false;
            serialized.FindProperty("m_KeepVertices").boolValue = false;
            serialized.FindProperty("m_KeepIndices").boolValue = false;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
        return mesh;
    }
}
