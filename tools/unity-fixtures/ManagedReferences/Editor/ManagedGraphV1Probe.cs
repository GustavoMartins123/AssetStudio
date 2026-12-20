#if UNITY_2020_3 && !UNITY_2021_2_OR_NEWER
using AssetStudioFixtures;
using System.IO;
using UnityEditor;
using UnityEngine;

// The v1 registry uses positional IDs. Unity 2020 has no ManagedReferenceUtility.
public static class ManagedGraphV1Probe
{
    private const string Prefab = "Assets/ManagedGraphV1.prefab";
    private static string Output => Path.GetFullPath(Path.Combine(Application.dataPath, "../GraphBundles"));

    public static void Build()
    {
        var go = new GameObject("ManagedGraphV1");
        var host = go.AddComponent<ManagedGraphHost>();
        var a = new GraphBranch { weight = 17 };
        var b = new GraphLeaf { radius = 2.25f };
        a.next = b;
        b.next = a;
        a.group = new GraphEdges { label = "source", children = new GraphNode[] { b, b } };
        b.group = new GraphEdges { label = "sibling", children = new GraphNode[] { a } };
        host.root = a;
        host.aliases = new GraphNode[] { a, a, b };
        host.marker = 123456;
        Require(PrefabUtility.SaveAsPrefabAsset(go, Prefab) != null, "save prefab");
        Object.DestroyImmediate(go);
        Directory.CreateDirectory(Output);
        var build = new AssetBundleBuild { assetBundleName = "graph-source", assetNames = new[] { Prefab } };
        Require(BuildPipeline.BuildAssetBundles(Output, new[] { build },
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle
            | BuildAssetBundleOptions.StrictMode, BuildTarget.StandaloneWindows64) != null, "build");
        Inspect("graph-source", false);
    }

    public static void Verify()
    {
        Inspect("graph-source", false);
        Inspect("graph-edited", true);
        Inspect("graph-edited", true);
        Inspect("graph-restored", false);
        Debug.Log("ManagedGraphV1Probe PASS after reload");
    }

    private static void Inspect(string name, bool edited)
    {
        var bundle = AssetBundle.LoadFromFile(Path.Combine(Output, name));
        Require(bundle != null, "load " + name);
        try
        {
            var host = bundle.LoadAsset<GameObject>(Prefab).GetComponent<ManagedGraphHost>();
            Require(host && host.marker == 123456 && host.aliases.Length == 3, "host");
            var a = host.root;
            var b = host.aliases[2];
            Require(a != b && a == host.aliases[0] && a == host.aliases[1] && b.next == a
                && b.group.children[0] == a && a.next == b, "cycle and aliases");
            Require(b is GraphLeaf && ((GraphLeaf)b).radius == 2.25f && b.group.label == "sibling", "sibling");
            Require(a.group.children.Length == 2 && a.group.children[0] == b
                && a.group.children[1] == (edited ? a : b), "nested references");
            if (edited)
                Require(a is GraphLeaf && ((GraphLeaf)a).radius == 9.5f && a.group.label == "edited", "edited");
            else
                Require(a is GraphBranch && ((GraphBranch)a).weight == 17 && a.group.label == "source", "source");
            string serialized = EditorJsonUtility.ToJson(host);
            Require(serialized.Contains("\"root\":{\"id\":0}")
                && serialized.Contains("\"aliases\":[{\"id\":0},{\"id\":0},{\"id\":1}]")
                && serialized.Contains("\"references\":{\"version\":1,\"00000000\":")
                && serialized.Contains("\"00000001\":{\"type\":{\"class\":\"GraphLeaf\"")
                && serialized.Contains("\"00000002\":{\"type\":{\"class\":\"Terminus\""), "registry version and IDs");
            Debug.Log("ManagedGraphV1Probe PASS " + name + " shared=true cycle=true " + serialized);
        }
        finally { bundle.Unload(true); }
    }

    private static void Require(bool valid, string field)
    {
        if (!valid) throw new InvalidDataException("ManagedGraphV1Probe failed on " + field);
    }
}
#endif
