// Run Build and Verify with -batchmode -executeMethod in an external Unity 6000.5 project.
// Verify receives -editedBundle, -proofDir and -samples (Blender world-space triangle samples).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Rendering;

public static class AnimatedMeshProof
{
    static readonly string[] Slots = { "Cobalt", "Amber" };
    static readonly Color[] Colors = { new Color(.045f,.33f,.88f), new Color(1f,.36f,.045f) };
    const string Root = "Sail";
    const string Clip = "Gust";
    const int Rows = 14;
    const int Columns = 10;

    static void Check(bool condition, string error)
    {
        if (!condition) throw new InvalidDataException(error);
    }

    static Transform Child(string name, Transform parent, Vector3 position)
    {
        var child = new GameObject(name).transform;
        child.SetParent(parent, false);
        child.localPosition = position;
        return child;
    }

    public static void Build()
    {
        var root = new GameObject(Root);
        var lower = Child("Mast", root.transform, Vector3.zero);
        var upper = Child("Tip", lower, Vector3.up);
        var cloth = Child("Cloth", root.transform, Vector3.zero);
        var renderer = cloth.gameObject.AddComponent<SkinnedMeshRenderer>();
        renderer.bones = new[] { lower, upper };
        renderer.rootBone = lower;
        renderer.quality = SkinQuality.Bone4;
        var positions = new List<Vector3>();
        var uvs = new List<Vector2>();
        var weights = new List<BoneWeight>();
        var deltas = new List<Vector3>();
        var triangles = new[] { new List<int>(), new List<int>() };
        for (int r = 0; r <= Rows; r++)
        for (int c = 0; c <= Columns; c++)
        {
            float u = (float)c / Columns, v = (float)r / Rows;
            float x = (u - .5f) * (1.7f - .95f * v) - v * .25f;
            float z = Mathf.Sin(u * Mathf.PI) * (.15f + .08f * Mathf.Cos(v * Mathf.PI * 3));
            positions.Add(new Vector3(x, v * 2, z));
            uvs.Add(new Vector2(u, v));
            weights.Add(new BoneWeight { boneIndex0 = 0, weight0 = 1-v, boneIndex1 = 1, weight1 = v });
            deltas.Add(new Vector3(0, .12f * u * v, .35f * v * Mathf.Sin(u * Mathf.PI)));
            if (r == Rows || c == Columns) continue;
            int i = positions.Count - 1, j = i + Columns + 1;
            triangles[(c / 3 + r / 4) % 2].AddRange(new[] { i,j,i+1, i+1,j,j+1 });
        }
        var mesh = new Mesh { name = "Canvas", subMeshCount = 2 };
        mesh.SetVertices(positions);
        mesh.SetUVs(0, uvs);
        mesh.bindposes = renderer.bones.Select(b => b.worldToLocalMatrix * cloth.localToWorldMatrix).ToArray();
        mesh.boneWeights = weights.ToArray();
        for (int i = 0; i < 2; i++) mesh.SetTriangles(triangles[i], i);
        mesh.RecalculateNormals();
        mesh.AddBlendShapeFrame("Billow", 100, deltas.ToArray(), null, null);
        AssetDatabase.CreateAsset(mesh, "Assets/Canvas.asset");
        renderer.sharedMesh = mesh;
        var shader = Shader.Find("Standard");
        Check(shader != null, "Built-in Standard shader unavailable");
        renderer.sharedMaterials = Slots.Select((slot, i) => {
            var mat = new Material(shader) { name = slot, color = Colors[i] };
            AssetDatabase.CreateAsset(mat, "Assets/" + slot + ".mat");
            return mat;
        }).ToArray();
        renderer.localBounds = new Bounds(Vector3.up, Vector3.one * 4);
        var clip = new AnimationClip { name = Clip, frameRate = 24 };
        void Curve(string path, Type type, string prop, float peak)
        {
            var curve = new AnimationCurve(new Keyframe(0,0), new Keyframe(.5f,peak), new Keyframe(1,0));
            for (int i = 0; i < curve.length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
                AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
            }
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, type, prop), curve);
        }
        Curve("Mast/Tip", typeof(Transform), "m_LocalPosition.x", .55f);
        Curve("Cloth", typeof(SkinnedMeshRenderer), "blendShape.Billow", 100);
        AssetDatabase.CreateAsset(clip, "Assets/Gust.anim");
        PrefabUtility.SaveAsPrefabAsset(root, "Assets/Sail.prefab");
        UnityEngine.Object.DestroyImmediate(root);
        AssetDatabase.SaveAssets();
        Directory.CreateDirectory("Proof");
        var build = new AssetBundleBuild { assetBundleName = "sail.bundle",
            assetNames = new[] { "Assets/Sail.prefab", "Assets/Gust.anim", "Assets/Canvas.asset" } };
        var result = BuildPipeline.BuildAssetBundles("Proof", new[] { build },
            BuildAssetBundleOptions.StrictMode | BuildAssetBundleOptions.ForceRebuildAssetBundle |
            BuildAssetBundleOptions.ChunkBasedCompression, BuildTarget.StandaloneWindows64);
        Check(result != null, "Animated fixture build failed");
        Debug.Log($"SAIL_BUILT Unity={Application.unityVersion} vertices={mesh.vertexCount} indices={triangles.Sum(t=>t.Count)}");
    }

    static string Arg(string key)
    {
        var args = Environment.GetCommandLineArgs();
        int idx = Array.IndexOf(args, key);
        Check(idx >= 0 && idx + 1 < args.Length, "Missing " + key);
        return args[idx + 1];
    }

    public static void Verify()
    {
        var bundle = AssetBundle.LoadFromFile(Arg("-editedBundle"));
        Check(bundle != null, "Edited bundle refused by Unity");
        var source = bundle.LoadAsset<GameObject>("Assets/Sail.prefab");
        var clip = bundle.LoadAsset<AnimationClip>("Assets/Gust.anim");
        Check(source != null && clip != null && clip.name == Clip && Mathf.Abs(clip.length - 1) < 1e-5f, "Missing clip or prefab");
        var root = UnityEngine.Object.Instantiate(source);
        var smr = root.GetComponentInChildren<SkinnedMeshRenderer>();
        var mesh = smr.sharedMesh;
        var tip = root.transform.Find("Mast/Tip");
        Check(tip != null && smr.transform.parent == root.transform && smr.transform.name == "Cloth", "Broken hierarchy");
        Check(smr.bones.SequenceEqual(new[] { tip.parent, tip }) && smr.rootBone == tip.parent && mesh.bindposes.Length == 2, "Broken skeleton");
        Check(smr.sharedMaterials.Select(m => m.name).SequenceEqual(Slots) && mesh.subMeshCount == 2, "Wrong material assignments");
        Check(mesh.blendShapeCount == 1 && mesh.GetBlendShapeName(0) == "Billow", "Wrong blend shape");
        var samples = File.ReadAllLines(Arg("-samples"));
        int cursor = 0;
        float maximum = 0;
        Color32[] firstPixels = null;
        var animator = root.AddComponent<Animator>();
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        var graph = PlayableGraph.Create("SailProof");
        graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
        var output = AnimationPlayableOutput.Create(graph, "Sail", animator);
        var player = AnimationClipPlayable.Create(graph, clip);
        output.SetSourcePlayable(player);
        graph.Play();
        foreach (int frame in new[] { 0, 6, 12, 18, 24 })
        {
            player.SetTime(frame / 24d);
            graph.Evaluate(0);
            float t = 1 - Mathf.Abs(frame / 12f - 1);
            Debug.Log($"SAIL_POSE frame={frame} tip={tip.localPosition:F6} bindY={mesh.bindposes[1].m13} morph={smr.GetBlendShapeWeight(0)}");
            Check(Mathf.Abs(tip.localPosition.x - t * .55f) < 1e-4f, "Wrong animated bone position");
            Check(Mathf.Abs(smr.GetBlendShapeWeight(0) - 100*t) < 1e-3f, "Wrong morph weight");
            var baked = new Mesh();
            smr.BakeMesh(baked);
            var vertices = baked.vertices;
            for (int slot = 0; slot < 2; slot++)
            {
                var indices = baked.GetIndices(slot);
                var faces = new List<Vector3[]>();
                for (int j = 0; j < indices.Length; j += 3)
                    faces.Add(new[] { vertices[indices[j]], vertices[indices[j+1]], vertices[indices[j+2]] });
                int count = faces.Count;
                for (int i = 0; i < count; i++)
                {
                    var row = samples[cursor++].Split(' ');
                    Check(int.Parse(row[0]) == frame && row[1] == Slots[slot] && row.Length == 11, "Material or topology mismatch");
                    var values = row.Skip(2).Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                    int best = -1;
                    float distance = float.PositiveInfinity;
                    for (int k = 0; k < faces.Count; k++)
                    for (int first = 0; first < 3; first++)
                    {
                        float error = 0;
                        for (int j = 0; j < 3; j++)
                        {
                            var v = new Vector3(values[j*3], values[j*3+1], values[j*3+2]);
                            error = Mathf.Max(error, Vector3.Distance(v, faces[k][(first + j) % 3]));
                        }
                        if (error < distance) { distance = error; best = k; }
                    }
                    Check(best >= 0 && distance < .0002f, $"Vertex mismatch at frame={frame} slot={slot} face={i} error={distance}");
                    faces.RemoveAt(best);
                    maximum = Mathf.Max(maximum, distance);
                }
            }
            Debug.Log($"SAIL_SAMPLE frame={frame} tipX={tip.localPosition.x} morph={smr.GetBlendShapeWeight(0)} vertices={baked.vertexCount} maxError={maximum}");
            if (frame == 0) firstPixels = Render(smr, baked, frame);
            if (frame == 12)
            {
                var peak = Render(smr, baked, frame);
                int changed = 0;
                for (int i = 0; i < peak.Length; i++)
                    if (Math.Abs((int)firstPixels[i].r - peak[i].r) + Math.Abs((int)firstPixels[i].b - peak[i].b) > 60)
                        changed++;
                Check(changed > 10000, "The two rendered poses did not move");
                Debug.Log($"SAIL_RENDER pixelsChanged={changed}");
            }
            UnityEngine.Object.DestroyImmediate(baked);
        }
        Check(cursor == samples.Length, "Unmatched Blender samples");
        graph.Destroy();
        Debug.Log($"SAIL_PASS Unity={Application.unityVersion} triangles={cursor} maxError={maximum} materials=Cobalt,Amber");
        UnityEngine.Object.DestroyImmediate(root);
        bundle.Unload(true);
    }

    static Color32[] Render(SkinnedMeshRenderer smr, Mesh baked, int frame)
    {
        // Batch mode does not advance the renderer's skinning cache between manual
        // graph evaluations. Render the exact BakeMesh output checked above.
        var pose = new GameObject("SampledPose");
        pose.AddComponent<MeshFilter>().sharedMesh = baked;
        pose.AddComponent<MeshRenderer>().sharedMaterials = smr.sharedMaterials;
        smr.enabled = false;
        var camera = new GameObject("ProofCamera").AddComponent<Camera>();
        camera.transform.position = new Vector3(0, .55f, -5);
        camera.orthographic = true;
        camera.orthographicSize = 1.06f;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(.04f,.06f,.1f);
        var light = new GameObject("Key").AddComponent<Light>();
        light.type = LightType.Directional;
        light.transform.rotation = Quaternion.Euler(20,-28,0);
        light.intensity = 1.35f;
        var rt = new RenderTexture(960, 960, 24);
        var previous = RenderTexture.active;
        camera.targetTexture = rt;
        camera.Render();
        RenderTexture.active = rt;
        var pixels = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
        pixels.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        pixels.Apply();
        var all = pixels.GetPixels32();
        Check(all.Count(p => p.b > p.r + 60) > 10000 && all.Count(p => p.r > p.b + 60) > 10000, "Empty render or missing material");
        File.WriteAllBytes(Path.Combine(Arg("-proofDir"), $"unity-{frame}.png"), pixels.EncodeToPNG());
        RenderTexture.active = previous;
        camera.targetTexture = null;
        rt.Release();
        smr.enabled = true;
        foreach (var obj in new UnityEngine.Object[] { camera.gameObject, light.gameObject, pixels, rt, pose })
            UnityEngine.Object.DestroyImmediate(obj);
        return all;
    }
}
