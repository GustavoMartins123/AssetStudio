#if UNITY_2021_2_OR_NEWER
using System;
using System.Collections.Generic;
using System.IO;
using AssetStudioFixtures;
using UnityEditor;
using UnityEngine;
using UnityEngine.Serialization;

// Copy ManagedReferences into the Assets folder of an external Unity project.
public static class ManagedGraphProbe
{
    private static string Output => Path.GetFullPath(Path.Combine(Application.dataPath, "../GraphBundles"));

    public static void Build()
    {
        var go = new GameObject("ManagedGraph");
        var host = go.AddComponent<ManagedGraphHost>();
        var a = new GraphBranch { weight = 17 };
        var b = new GraphLeaf { radius = 2.25f };
        a.next = b;
        b.next = a;
        a.group = new GraphEdges { label = "source", children = new GraphNode[] { b, null, b } };
        b.group = new GraphEdges { label = "sibling", children = new GraphNode[] { a } };
        host.root = a;
        host.aliases = new GraphNode[] { a, a, b };
        host.marker = 123456;
        Require(ManagedReferenceUtility.SetManagedReferenceIdForObject(host, a, 101), "set root RID");
        Require(ManagedReferenceUtility.SetManagedReferenceIdForObject(host, b, 202), "set sibling RID");
        const string prefabPath = "Assets/ManagedGraph.prefab";
        Require(PrefabUtility.SaveAsPrefabAsset(go, prefabPath) != null, "serialize prefab");
        UnityEngine.Object.DestroyImmediate(go);
        Directory.CreateDirectory(Output);
        var build = new AssetBundleBuild { assetBundleName = "graph-source", assetNames = new[] { prefabPath } };
        var result = BuildPipeline.BuildAssetBundles(Output, new[] { build },
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle,
            BuildTarget.StandaloneWindows64);
        Require(result != null, "build AssetBundle");
        Inspect("graph-source", false);
    }

    public static void Verify()
    {
        Inspect("graph-source", false);
        Inspect("graph-edited", true);
        Inspect("graph-edited", true);
        Inspect("graph-restored", false);
        Debug.Log("ManagedGraphProbe PASS after reload");
    }

    private static void Inspect(string name, bool edited)
    {
        var bundle = AssetBundle.LoadFromFile(Path.Combine(Output, name));
        Require(bundle != null, "load " + name);
        try
        {
            var host = bundle.LoadAsset<GameObject>("Assets/ManagedGraph.prefab").GetComponent<ManagedGraphHost>();
            Require(host != null && host.marker == 123456, "host and ordinary field");
            var a = host.root;
            var b = host.aliases[2];
            Require(a == host.aliases[0] && a == host.aliases[1] && b.next == a && b.group.children[0] == a, "shared references");
            Require(ManagedReferenceUtility.GetManagedReferenceIdForObject(host, a) == 101 &&
                ManagedReferenceUtility.GetManagedReferenceIdForObject(host, b) == 202, "original RIDs");
            Require(b is GraphLeaf { radius: 2.25f } && b.group.label == "sibling", "unchanged sibling");
            var children = a.group.children;
            Require(children.Length == 3 && children[0] == children[2] && children[1] == null, "nested array");
            if (edited)
            {
                var c = a.next;
                Require(a is GraphLeaf { radius: 9.5f } && a.group.label == "edited" && children[0] == c, "polymorphic switch");
                Require(c is GraphBranch { weight: 42 } && c.next == a && c.group.label == "created", "new node cycle");
                Require(c.group.children.Length == 2 && c.group.children[0] == c && c.group.children[1] == b, "self cycle and alias");
                Require(ManagedReferenceUtility.GetManagedReferenceIdForObject(host, c) == 1, "allocated RID");
            }
            else
            {
                Require(a is GraphBranch { weight: 17 } && a.group.label == "source" && a.next == b && children[0] == b, "original payload");
            }
            var ids = ManagedReferenceUtility.GetManagedReferenceIds(host);
            var expected = new HashSet<long> { -2, 101, 202 }; // Unity includes the null sentinel.
            if (edited) expected.Add(1);
            Require(ids.Length == expected.Count && expected.SetEquals(ids), "registry IDs " + string.Join(",", ids));
            Debug.Log($"ManagedGraphProbe PASS {name} RIDs={string.Join(",", ids)} root={a.GetType().Name} label={a.group.label} aliases=shared cycle=verified");
        }
        finally { bundle.Unload(true); }
    }

    private static void Require(bool valid, string field)
    {
        if (!valid) throw new InvalidDataException("ManagedGraphProbe failed on " + field);
    }
}
#endif
