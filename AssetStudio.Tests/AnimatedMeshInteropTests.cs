#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AssetStudio.CLI;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class AnimatedMeshInteropTests
{
    private const string Cab = "CAB-94f47fd851c19a990bcf3081af025112";
    private const long Canvas = 1642208843005249392;
    private static string Fixtures => Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures");
    private static string Source => Path.Combine(Fixtures, "Unity", "6000.5", "animated-mesh", "sail.bundle");
    private static string BlenderEdit => Path.Combine(Fixtures, "Blender", "real-roundtrip", "sail-edited.glb");

    [Fact]
    public void ExplicitClipIsExportedWithJointAndShapeTracksAndBothMaterialSlots()
    {
        var temp = Directory.CreateTempSubdirectory("sail-export-");
        try
        {
            string output = Path.Combine(temp.FullName, "sail.glb");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CliRunner.Run(["export-scene", Source, "--scene-name", "Scene", "--root", Cab, "5147200314893696905",
                "--clip", Cab, "6112422756689805727", "--mode", "glb", "--output", output, "--no-manifest"], stdout, stderr);
            Assert.True(exit == 0, stderr.ToString());
            byte[] bytes = File.ReadAllBytes(output);
            using var doc = JsonDocument.Parse(bytes.AsMemory(20, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12))));
            var root = doc.RootElement;
            var clip = Assert.Single(root.GetProperty("animations").EnumerateArray());
            Assert.Equal("Gust", clip.GetProperty("name").GetString());
            var nodes = root.GetProperty("nodes");
            var targets = clip.GetProperty("channels").EnumerateArray().Select(c => c.GetProperty("target"))
                .ToDictionary(t => t.GetProperty("path").GetString()!, t => t.GetProperty("node").GetInt32());
            var joints = Assert.Single(root.GetProperty("skins").EnumerateArray()).GetProperty("joints");
            Assert.Equal(joints[1].GetInt32(), targets["translation"]);
            Assert.Equal("Tip", nodes[targets["translation"]].GetProperty("name").GetString());
            Assert.Equal("Cloth", nodes[targets["weights"]].GetProperty("name").GetString());
            var primitives = root.GetProperty("meshes")[0].GetProperty("primitives");
            Assert.Equal(new[] { "Cobalt", "Amber" }, primitives.EnumerateArray()
                .Select(p => root.GetProperty("materials")[p.GetProperty("material").GetInt32()].GetProperty("name").GetString()));
            var decoded = GltfMeshImporter.LoadFromGlbBytes(bytes);
            Assert.Equal(-1f, decoded.BindPoses[1].M13, 5);
            Assert.Equal("Billow", Assert.Single(decoded.BlendShapes).Name);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void BlenderEditPreservesSkinnedRendererClipAndMaterialBindings()
    {
        var temp = Directory.CreateTempSubdirectory("sail-reimport-");
        try
        {
            var spec = GltfMeshImporter.LoadFromFile(BlenderEdit, writeToStreamedResS: false);
            Assert.Equal(2, spec.SubMeshes.Length);
            Assert.Equal(840, spec.Indices.Length);
            Assert.EndsWith("/Mast/Tip", spec.BonePaths[1]);
            Assert.Equal(-1f, spec.BindPoses[1].M13, 5);
            var output = Path.Combine(temp.FullName, "sail.bundle");
            MeshEditor.WriteBundleEditedCopy(Source, Cab, Canvas, spec, output);
            using var manager = new AssetsManager();
            manager.LoadFiles(output);
            var file = Assert.Single(manager.assetsFileList);
            Assert.Equal("Gust", Assert.Single(file.Objects.OfType<AnimationClip>()).m_Name);
            var renderer = Assert.Single(file.Objects.OfType<SkinnedMeshRenderer>());
            Assert.Equal(2, renderer.m_Bones.Length);
            Assert.Equal(Canvas, renderer.m_Mesh.m_PathID);
            Assert.Equal(new[] { "Cobalt", "Amber" }, renderer.m_Materials.Select(p =>
                file.Objects.OfType<Material>().Single(m => m.m_PathID == p.m_PathID).m_Name));
            var mesh = Assert.Single(file.Objects.OfType<Mesh>());
            mesh.EnsureProcessed();
            Assert.Equal(spec.Positions, mesh.m_Vertices);
            Assert.Equal(spec.Indices, mesh.m_Indices);
            Assert.Equal("Billow", Assert.Single(mesh.m_Shapes!.channels).name);
            Assert.Equal(2, mesh.m_SubMeshes.Length);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SelectedClipsBindChildLegacyAnimationPathWithoutIncludingUnselectedClips()
    {
        using var manager = new AssetsManager();
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = "CAB-legacy-child-anim";
        sf.fullName = sf.fileName;
        sf.originalPath = sf.fileName;
        sf.reader = FileReader.OpenPlain(sf.fileName, new MemoryStream(Array.Empty<byte>()));
        sf.version = [2022, 3, 56, 1];
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_Externals = new List<FileIdentifier>();
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        lock (manager.loadLock)
        {
            manager.assetsFileList.Add(sf);
        }

        GameObject CreateGo(long pathId, string name)
        {
            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            go.assetsFile = sf;
            go.m_PathID = pathId;
            go.m_Name = name;
            go.m_IsActive = true;
            go.m_Components = [];
            sf.AddObject(go);
            return go;
        }

        Transform CreateTr(long pathId, GameObject owner, Transform? father)
        {
            var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
            tr.assetsFile = sf;
            tr.m_PathID = pathId;
            tr.m_GameObject = new PPtr<GameObject>(0, owner.m_PathID, sf);
            tr.m_LocalPosition = Vector3.Zero;
            tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
            tr.m_LocalScale = Vector3.One;
            tr.m_Children = [];
            tr.m_Father = father != null
                ? new PPtr<Transform>(0, father.m_PathID, sf)
                : new PPtr<Transform>(0, 0, sf);
            sf.AddObject(tr);
            return tr;
        }

        AnimationClip CreateLegacyClip(long pathId, string name, params string[] curvePaths)
        {
            var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
            clip.assetsFile = sf;
            clip.m_PathID = pathId;
            clip.m_Name = name;
            clip.m_Legacy = true;
            clip.m_SampleRate = 30f;
            clip.m_PositionCurves = curvePaths.Select(p => new Vector3Curve
            {
                path = p,
                curve = new AnimationCurve<Vector3>
                {
                    m_Curve =
                    [
                        new Keyframe<Vector3>
                        {
                            time = 0f,
                            value = new Vector3(1f, 2f, 3f)
                        }
                    ]
                }
            }).ToArray();
            sf.AddObject(clip);
            return clip;
        }

        var rootGo = CreateGo(10, "Rig");
        var rootTr = CreateTr(11, rootGo, null);
        var armAGo = CreateGo(20, "ArmA");
        var armATr = CreateTr(21, armAGo, rootTr);
        var tipAGo = CreateGo(22, "Tip");
        var tipATr = CreateTr(23, tipAGo, armATr);
        var armBGo = CreateGo(30, "ArmB");
        var armBTr = CreateTr(31, armBGo, rootTr);
        var tipBGo = CreateGo(32, "Tip");
        var tipBTr = CreateTr(33, tipBGo, armBTr);

        var selectedClip = CreateLegacyClip(40, "Selected", "", "Tip");
        var unselectedClip = CreateLegacyClip(41, "Unselected", "");

        var legacyAnim = (Animation)RuntimeHelpers.GetUninitializedObject(typeof(Animation));
        legacyAnim.assetsFile = sf;
        legacyAnim.m_PathID = 34;
        legacyAnim.m_GameObject = new PPtr<GameObject>(0, armBGo.m_PathID, sf);
        legacyAnim.m_Animations =
        [
            new PPtr<AnimationClip>(0, selectedClip.m_PathID, sf),
            new PPtr<AnimationClip>(0, unselectedClip.m_PathID, sf)
        ];
        sf.AddObject(legacyAnim);

        rootTr.m_Children = [new PPtr<Transform>(0, armATr.m_PathID, sf), new PPtr<Transform>(0, armBTr.m_PathID, sf)];
        armATr.m_Children = [new PPtr<Transform>(0, tipATr.m_PathID, sf)];
        armBTr.m_Children = [new PPtr<Transform>(0, tipBTr.m_PathID, sf)];

        rootGo.m_Components = [new PPtr<Component>(0, rootTr.m_PathID, sf)];
        armAGo.m_Components = [new PPtr<Component>(0, armATr.m_PathID, sf)];
        tipAGo.m_Components = [new PPtr<Component>(0, tipATr.m_PathID, sf)];
        armBGo.m_Components = [new PPtr<Component>(0, armBTr.m_PathID, sf), new PPtr<Component>(0, legacyAnim.m_PathID, sf)];
        tipBGo.m_Components = [new PPtr<Component>(0, tipBTr.m_PathID, sf)];

        using var selectedOnly = ModelConverter.CreateForScene(
            "Scene",
            [rootGo],
            includeInactive: true,
            includeAnimations: true,
            sceneOptions: new SceneConversionOptions { SelectedClips = [selectedClip] });

        var exported = Assert.Single(selectedOnly.AnimationList);
        Assert.Equal("Selected", exported.Name);
        Assert.Equal(
            new[] { "Scene/Rig/ArmB", "Scene/Rig/ArmB/Tip" },
            exported.TrackList.Select(t => t.Path).ToArray());

        using var discoveredAll = ModelConverter.CreateForScene(
            "Scene",
            [rootGo],
            includeInactive: true,
            includeAnimations: true);

        Assert.Equal(2, discoveredAll.AnimationList.Count);
        Assert.Contains(discoveredAll.AnimationList, a => a.Name == "Selected");
        Assert.Contains(discoveredAll.AnimationList, a => a.Name == "Unselected");
    }
}
