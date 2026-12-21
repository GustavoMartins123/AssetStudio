#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

public sealed class Scene3DPickingAndPbrTests
{
    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.version = new[] { 2022, 3, 56, 1 };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static Texture2D CreateSyntheticTexture(SerializedFile sf, long pathId, string name)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.assetsFile = sf;
        tex.version = sf.version;
        tex.m_PathID = pathId;
        tex.type = ClassIDType.Texture2D;
        tex.m_Name = name;
        tex.m_Width = 16;
        tex.m_Height = 16;
        sf.AddObject(tex);
        return tex;
    }

    private static Shader CreateSyntheticShader(SerializedFile sf, long pathId, string shaderName)
    {
        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.assetsFile = sf;
        shader.version = sf.version;
        shader.m_PathID = pathId;
        shader.type = ClassIDType.Shader;
        shader.m_Name = shaderName;
        shader.m_ParsedForm = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        shader.m_ParsedForm.m_Name = shaderName;
        sf.AddObject(shader);
        return shader;
    }

    private static Mesh CreateUnitCubeMesh(SerializedFile sf, long pathId, string name)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = sf.version;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = name;
        typeof(Mesh)
            .GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(mesh, true);
        mesh.m_VertexCount = 8;
        mesh.m_Vertices =
        [
            -0.5f, -0.5f, -0.5f,  0.5f, -0.5f, -0.5f,  0.5f,  0.5f, -0.5f, -0.5f,  0.5f, -0.5f,
            -0.5f, -0.5f,  0.5f,  0.5f, -0.5f,  0.5f,  0.5f,  0.5f,  0.5f, -0.5f,  0.5f,  0.5f
        ];
        mesh.m_Normals =
        [
            0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f, 0f, 0f, -1f,
            0f, 0f,  1f, 0f, 0f,  1f, 0f, 0f,  1f, 0f, 0f,  1f
        ];
        mesh.m_Indices =
        [
            0, 1, 2, 0, 2, 3,
            4, 6, 5, 4, 7, 6,
            0, 4, 5, 0, 5, 1,
            2, 6, 7, 2, 7, 3,
            0, 3, 7, 0, 7, 4,
            1, 5, 6, 1, 6, 2
        ];
        mesh.m_SubMeshes = new[]
        {
            new SubMesh
            {
                firstByte = 0,
                indexCount = (uint)mesh.m_Indices.Count,
                topology = GfxPrimitiveType.Triangles,
                localAABB = new AABB
                {
                    m_Center = new AssetStudio.Vector3(0f, 0f, 0f),
                    m_Extent = new AssetStudio.Vector3(0.5f, 0.5f, 0.5f)
                }
            }
        };
        sf.AddObject(mesh);
        return mesh;
    }

    private static Material CreateSyntheticMaterial(
        SerializedFile sf,
        long pathId,
        string name,
        Shader? shader = null,
        KeyValuePair<string, Color>[]? colors = null,
        KeyValuePair<string, float>[]? floats = null,
        KeyValuePair<string, UnityTexEnv>[]? texEnvs = null,
        string[]? keywords = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = sf;
        mat.version = sf.version;
        mat.m_PathID = pathId;
        mat.type = ClassIDType.Material;
        mat.m_Name = name;
        mat.m_Shader = shader != null
            ? new PPtr<Shader>(0, shader.m_PathID, sf)
            : new PPtr<Shader>(0, 0, sf);
        mat.m_ValidKeywords = keywords ?? Array.Empty<string>();
        mat.m_SavedProperties = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
        mat.m_SavedProperties.m_Colors = colors ?? Array.Empty<KeyValuePair<string, Color>>();
        mat.m_SavedProperties.m_Floats = floats ?? Array.Empty<KeyValuePair<string, float>>();
        mat.m_SavedProperties.m_TexEnvs = texEnvs ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>();
        sf.AddObject(mat);
        return mat;
    }

    private static UnityTexEnv CreateTexEnv(SerializedFile sf, Texture2D tex)
        => new(new PPtr<Texture>(0, tex.m_PathID, sf), new AssetStudio.Vector2(1f, 1f), new AssetStudio.Vector2(0f, 0f));

    private static GameObject AddRenderedGameObject(
        SerializedFile sf,
        ref long nextPathId,
        string name,
        Mesh mesh,
        Material? material,
        AssetStudio.Vector3 localPos,
        int layer = 0)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = nextPathId++;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = layer;
        sf.AddObject(go);

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = nextPathId++;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalPosition = localPos;
        tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        tr.m_Father = new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        sf.AddObject(tr);

        var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
        mf.assetsFile = sf;
        mf.m_PathID = nextPathId++;
        mf.type = ClassIDType.MeshFilter;
        mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        sf.AddObject(mf);

        var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        mr.assetsFile = sf;
        mr.m_PathID = nextPathId++;
        mr.type = ClassIDType.MeshRenderer;
        mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mr.m_Enabled = true;
        mr.m_Materials = material != null
            ? new[] { new PPtr<Material>(0, material.m_PathID, sf) }
            : Array.Empty<PPtr<Material>>();
        sf.AddObject(mr);

        go.m_Transform = tr;
        go.m_MeshFilter = mf;
        go.m_MeshRenderer = mr;
        go.m_Components = new[]
        {
            new PPtr<Component>(0, tr.m_PathID, sf),
            new PPtr<Component>(0, mf.m_PathID, sf),
            new PPtr<Component>(0, mr.m_PathID, sf)
        };
        return go;
    }

    [Fact]
    public void RayPicker_CloserVsFartherAabb_ReturnsClosestHitAndHandlesMiss()
    {
        var nearItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "NearBox",
            WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(0f, 0f, -5f),
            WorldMin = new System.Numerics.Vector3(-1f, -1f, -6f),
            WorldMax = new System.Numerics.Vector3(1f, 1f, -4f)
        };
        var farItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 0,
            Name = "FarBox",
            WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(0f, 0f, -15f),
            WorldMin = new System.Numerics.Vector3(-1f, -1f, -16f),
            WorldMax = new System.Numerics.Vector3(1f, 1f, -14f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "PickingTest",
            Items = [farItem, nearItem]
        };

        var hit = Scene3DRayPicker.PickClosestItem(
            new System.Numerics.Vector3(0f, 0f, 0f),
            new System.Numerics.Vector3(0f, 0f, -1f),
            snapshot);

        Assert.NotNull(hit);
        Assert.Same(nearItem, hit!.Item);
        Assert.False(hit.UsedTriangleTest);
        Assert.Equal(4f, hit.Distance, 3);
        Assert.Equal(new System.Numerics.Vector3(0f, 0f, -4f), hit.WorldHitPoint);

        // Ray missing all items returns null
        var miss = Scene3DRayPicker.PickClosestItem(
            new System.Numerics.Vector3(10f, 10f, 0f),
            new System.Numerics.Vector3(0f, 0f, -1f),
            snapshot);
        Assert.Null(miss);
    }

    [Fact]
    public void RayPicker_NarrowPhaseTriangleTest_SkipsAabbCornerMissAndHitsMeshBehind()
    {
        // Front mesh is a single right triangle occupying ONLY the bottom-left half (x + y <= 0) of [-1,1]x[-1,1] at z=0
        var frontTriMesh = new Scene3DOccluderMesh(
            positions:
            [
                -1f, -1f, 0f,
                 1f, -1f, 0f,
                -1f,  1f, 0f
            ],
            indices: [0, 1, 2]);

        // Back mesh is a full quad covering all of [-1,1]x[-1,1] at z=0
        var backQuadMesh = new Scene3DOccluderMesh(
            positions:
            [
                -1f, -1f, 0f,
                 1f, -1f, 0f,
                 1f,  1f, 0f,
                -1f,  1f, 0f
            ],
            indices: [0, 1, 2, 0, 2, 3]);

        var frontItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "FrontDiagonalTriangle",
            WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(0f, 0f, -4f),
            WorldMin = new System.Numerics.Vector3(-1f, -1f, -4.1f),
            WorldMax = new System.Numerics.Vector3(1f, 1f, -3.9f)
        };
        var backItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 1,
            Name = "BackFullQuad",
            WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(0f, 0f, -8f),
            WorldMin = new System.Numerics.Vector3(-1f, -1f, -8.1f),
            WorldMax = new System.Numerics.Vector3(1f, 1f, -7.9f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "TriangleNarrowPhaseTest",
            Items = [frontItem, backItem]
        };
        var occluders = new Dictionary<int, Scene3DOccluderMesh>
        {
            [0] = frontTriMesh,
            [1] = backQuadMesh
        };

        // Ray through upper-right corner (0.6, 0.6) passes through FrontDiagonalTriangle's AABB,
        // misses its triangle (0.6 + 0.6 > 0), and MUST hit BackFullQuad at distance 8!
        var cornerHit = Scene3DRayPicker.PickClosestItem(
            new System.Numerics.Vector3(0.6f, 0.6f, 0f),
            new System.Numerics.Vector3(0f, 0f, -1f),
            snapshot,
            occluderMeshesByMeshIndex: occluders);

        Assert.NotNull(cornerHit);
        Assert.Same(backItem, cornerHit!.Item);
        Assert.True(cornerHit.UsedTriangleTest);
        Assert.Equal(8f, cornerHit.Distance, 3);

        // Ray through bottom-left (-0.5, -0.5) hits FrontDiagonalTriangle at distance 4!
        var frontHit = Scene3DRayPicker.PickClosestItem(
            new System.Numerics.Vector3(-0.5f, -0.5f, 0f),
            new System.Numerics.Vector3(0f, 0f, -1f),
            snapshot,
            occluderMeshesByMeshIndex: occluders);

        Assert.NotNull(frontHit);
        Assert.Same(frontItem, frontHit!.Item);
        Assert.True(frontHit.UsedTriangleTest);
        Assert.Equal(4f, frontHit.Distance, 3);
    }

    [Fact]
    public void RayPicker_VisibilityFilterAndCameraUnprojection_SkipHiddenLayersAndAlignWithForward()
    {
        var hiddenLayerItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "HiddenLayerWall",
            Layer = 5,
            WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(0f, 0f, -3f),
            WorldMin = new System.Numerics.Vector3(-2f, -2f, -3.5f),
            WorldMax = new System.Numerics.Vector3(2f, 2f, -2.5f)
        };
        var visibleLayerItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 0,
            Name = "DefaultLayerProp",
            Layer = 0,
            WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(0f, 0f, -10f),
            WorldMin = new System.Numerics.Vector3(-2f, -2f, -10.5f),
            WorldMax = new System.Numerics.Vector3(2f, 2f, -9.5f)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "FilterTest",
            Items = [hiddenLayerItem, visibleLayerItem]
        };

        var cam = new FreeFlyCameraState
        {
            Position = new System.Numerics.Vector3(0f, 0f, 0f),
            YawRadians = MathF.PI, // looking along -Z
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.1f,
            FarPlane = 500f
        };
        var vp = cam.ComputeViewProjectionMatrix(16f / 9f);
        Assert.True(Scene3DRayPicker.CreateCameraRayFromViewportPoint(640f, 360f, 1280f, 720f, vp, out var origin, out var dir));
        Assert.True(System.Numerics.Vector3.Dot(dir, cam.Forward) > 0.999f);

        var hit = Scene3DRayPicker.PickClosestItem(
            origin,
            dir,
            snapshot,
            visibilityFilter: it => it.Layer == 0);

        Assert.NotNull(hit);
        Assert.Same(visibleLayerItem, hit!.Item);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SecondaryMaps_SceneBuildKeepsEveryRendererAndDeduplicatesSharedMaps(bool streaming)
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "CAB-many-normals");
        var mesh = CreateUnitCubeMesh(file, 10, "Cube");
        var shader = CreateSyntheticShader(file, 11, "Universal Render Pipeline/Lit");
        var albedo = CreateSyntheticTexture(file, 12, "Common");
        long id = 100;
        const int count = 513;
        var roots = new List<GameObject>();
        for (int i = 0; i < count; i++)
        {
            var normal = CreateSyntheticTexture(file, id++, $"Normal{i}");
            var material = CreateSyntheticMaterial(file, id++, $"Mat{i}", shader, texEnvs:
                [new("_BaseMap", CreateTexEnv(file, albedo)), new("_BumpMap", CreateTexEnv(file, normal))]);
            roots.Add(AddRenderedGameObject(file, ref id, $"Box{i}", mesh, material, new AssetStudio.Vector3(i, 0, 0)));
        }
        var scene = streaming
            ? Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(manager, null, roots, "Stream", true,
                0, _ => null, (_, _) => false)
            : Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "Eager");
        Assert.NotNull(scene);
        Assert.Equal(count, scene.Items.Count);
        Assert.Equal(count + 1, scene.UniqueTextures.Count);
        Assert.Single(scene.Items.Select(item => item.TextureIndex).Distinct());
        Assert.Equal(count, scene.Items.Select(item => item.NormalTextureIndex).Distinct().Count());
        Assert.All(scene.Items, item => Assert.True(scene.UniqueTextures[item.NormalTextureIndex].IsNormalMap));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StreamingMaterialChain_UsesInheritedMapBeyondEightLevelsAndStopsOnCycles(bool cycle)
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "CAB-variant-chain");
        var cube = CreateUnitCubeMesh(file, 10, "Cube");
        var shader = CreateSyntheticShader(file, 11, "Universal Render Pipeline/Lit");
        var albedo = CreateSyntheticTexture(file, 12, "ParentMap");
        var root = CreateSyntheticMaterial(file, 13, "Ancestor", shader,
            texEnvs: [new("_BaseMap", CreateTexEnv(file, albedo))]);
        Material leaf = root;
        long id = 100;
        for (int i = 0; i < 20; i++)
        {
            var variant = CreateSyntheticMaterial(file, id++, $"Variant{i}", shader);
            variant.m_Parent = new PPtr<Material>(0, leaf.m_PathID, file);
            leaf = variant;
        }
        if (cycle) root.m_Parent = new PPtr<Material>(0, leaf.m_PathID, file);
        var go = AddRenderedGameObject(file, ref id, "Box", cube, leaf, new AssetStudio.Vector3(1, 0, 0));
        var scene = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(manager, null, [go],
            "Variants", true, 0, _ => null, (_, _) => false);
        Assert.NotNull(scene);
        var item = Assert.Single(scene.Items);
        Assert.Equal(0, item.TextureIndex);
        Assert.Equal(AssetHandle.BuildUniqueID(file, albedo.m_PathID), Assert.Single(scene.UniqueTextures).AssetUniqueId);
    }

    [Fact]
    public void Scene3DBuilder_PbrMapsDoubleSidedToonUnlitAndFallback_ResolveAndClassifyAccurately()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-pbr-scene");
        var cube = CreateUnitCubeMesh(sf, 100, "PropCube");

        var albedoTex = CreateSyntheticTexture(sf, 201, "T_Albedo");
        var normalTex = CreateSyntheticTexture(sf, 202, "T_Normal");
        var metalGlossTex = CreateSyntheticTexture(sf, 203, "T_MetalGloss");
        var hdrpMaskTex = CreateSyntheticTexture(sf, 204, "T_HdrpMask");
        var gltfOrmTex = CreateSyntheticTexture(sf, 205, "T_GltfOrm");
        var aoTex = CreateSyntheticTexture(sf, 206, "T_AO");
        var emissionTex = CreateSyntheticTexture(sf, 207, "T_Emission");

        var urpLitShader = CreateSyntheticShader(sf, 301, "Universal Render Pipeline/Lit");
        var hdrpLitShader = CreateSyntheticShader(sf, 302, "HDRP/Lit");
        var toonShader = CreateSyntheticShader(sf, 303, "Custom/MToonStylized");
        var unlitShader = CreateSyntheticShader(sf, 304, "Universal Render Pipeline/Unlit");

        // 1) URP Lit with _BumpMap + _BumpScale + _MetallicGlossMap + _EmissionMap + HDR emission + _Cull=0 (double-sided)
        var urpMat = CreateSyntheticMaterial(
            sf,
            401,
            "Mat_UrpMetal",
            urpLitShader,
            colors:
            [
                new KeyValuePair<string, Color>("_BaseColor", new Color(0.9f, 0.85f, 0.8f, 1f)),
                new KeyValuePair<string, Color>("_EmissionColor", new Color(2.5f, 1.2f, 0.4f, 1f))
            ],
            floats:
            [
                new KeyValuePair<string, float>("_BumpScale", 1.75f),
                new KeyValuePair<string, float>("_Cull", 0f)
            ],
            texEnvs:
            [
                new KeyValuePair<string, UnityTexEnv>("_BaseMap", CreateTexEnv(sf, albedoTex)),
                new KeyValuePair<string, UnityTexEnv>("_BumpMap", CreateTexEnv(sf, normalTex)),
                new KeyValuePair<string, UnityTexEnv>("_MetallicGlossMap", CreateTexEnv(sf, metalGlossTex)),
                new KeyValuePair<string, UnityTexEnv>("_EmissionMap", CreateTexEnv(sf, emissionTex))
            ],
            keywords: ["_EMISSION"]);

        // 2) HDRP Lit with _MaskMap (packing kind 2) + _DoubleSidedEnable = 1
        var hdrpMat = CreateSyntheticMaterial(
            sf,
            402,
            "Mat_HdrpPanel",
            hdrpLitShader,
            floats:
            [
                new KeyValuePair<string, float>("_DoubleSidedEnable", 1f)
            ],
            texEnvs:
            [
                new KeyValuePair<string, UnityTexEnv>("_BaseColorMap", CreateTexEnv(sf, albedoTex)),
                new KeyValuePair<string, UnityTexEnv>("_MaskMap", CreateTexEnv(sf, hdrpMaskTex))
            ]);

        // 3) glTF metallic-roughness map (packing kind 3)
        var gltfMat = CreateSyntheticMaterial(
            sf,
            403,
            "Mat_GltfOrm",
            urpLitShader,
            texEnvs:
            [
                new KeyValuePair<string, UnityTexEnv>("_BaseMap", CreateTexEnv(sf, albedoTex)),
                new KeyValuePair<string, UnityTexEnv>("_MetallicRoughnessMap", CreateTexEnv(sf, gltfOrmTex))
            ]);

        // 4) Standalone OcclusionMap (packing kind 4)
        var aoOnlyMat = CreateSyntheticMaterial(
            sf,
            404,
            "Mat_AoOnly",
            urpLitShader,
            texEnvs:
            [
                new KeyValuePair<string, UnityTexEnv>("_BaseMap", CreateTexEnv(sf, albedoTex)),
                new KeyValuePair<string, UnityTexEnv>("_OcclusionMap", CreateTexEnv(sf, aoTex))
            ]);

        // 5) Toon / stylized shader
        var toonMat = CreateSyntheticMaterial(
            sf,
            405,
            "Mat_CharacterCel",
            toonShader,
            texEnvs:
            [
                new KeyValuePair<string, UnityTexEnv>("_MainTex", CreateTexEnv(sf, albedoTex))
            ]);

        // 6) Unlit shader
        var unlitMat = CreateSyntheticMaterial(
            sf,
            406,
            "Mat_UiScreen",
            unlitShader,
            texEnvs:
            [
                new KeyValuePair<string, UnityTexEnv>("_BaseMap", CreateTexEnv(sf, albedoTex))
            ]);

        long nextId = 500;
        var roots = new List<GameObject>
        {
            AddRenderedGameObject(sf, ref nextId, "UrpObject", cube, urpMat, new AssetStudio.Vector3(0, 0, 0)),
            AddRenderedGameObject(sf, ref nextId, "HdrpObject", cube, hdrpMat, new AssetStudio.Vector3(3, 0, 0)),
            AddRenderedGameObject(sf, ref nextId, "GltfObject", cube, gltfMat, new AssetStudio.Vector3(6, 0, 0)),
            AddRenderedGameObject(sf, ref nextId, "AoObject", cube, aoOnlyMat, new AssetStudio.Vector3(9, 0, 0)),
            AddRenderedGameObject(sf, ref nextId, "ToonObject", cube, toonMat, new AssetStudio.Vector3(12, 0, 0)),
            AddRenderedGameObject(sf, ref nextId, "UnlitObject", cube, unlitMat, new AssetStudio.Vector3(15, 0, 0)),
            AddRenderedGameObject(sf, ref nextId, "FallbackObject", cube, null, new AssetStudio.Vector3(18, 0, 0))
        };

        var snap = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "PbrFidelityStage");

        Assert.Equal(7, snap.Items.Count);
        Assert.Equal(4, snap.PbrItemCount);
        Assert.Equal(1, snap.ToonItemCount);
        Assert.Equal(1, snap.UnlitItemCount);
        Assert.Equal(1, snap.FallbackItemCount);

        var urpItem = snap.Items[0];
        Assert.Equal(Scene3DShadingMode.PbrApproximation, urpItem.ShadingMode);
        Assert.True(urpItem.IsDoubleSided);
        Assert.False(urpItem.IsToon);
        Assert.True(urpItem.NormalTextureIndex >= 0);
        Assert.Equal(1.75f, urpItem.NormalScale, 3);
        Assert.True(urpItem.MaskTextureIndex >= 0);
        Assert.Equal(1, urpItem.MaskPackingKind);
        Assert.True(snap.UniqueTextures[urpItem.MaskTextureIndex].PreserveAlpha); // Smoothness alpha preserved!
        Assert.True(urpItem.EmissionTextureIndex >= 0);
        Assert.True(urpItem.EmissionColor.X > 2.0f);
        Assert.Equal("Mat_UrpMetal", urpItem.MaterialName);
        Assert.Equal("Universal Render Pipeline/Lit", urpItem.ShaderName);
        Assert.Equal("CAB-pbr-scene", urpItem.MaterialSourceFileName);
        Assert.Equal(401L, urpItem.MaterialPathId);
        Assert.Equal("CAB-pbr-scene", urpItem.MeshSourceFileName);
        Assert.Equal(100L, urpItem.MeshPathId);

        var hdrpItem = snap.Items[1];
        Assert.Equal(Scene3DShadingMode.PbrApproximation, hdrpItem.ShadingMode);
        Assert.True(hdrpItem.IsDoubleSided);
        Assert.True(hdrpItem.MaskTextureIndex >= 0);
        Assert.Equal(2, hdrpItem.MaskPackingKind);
        Assert.True(snap.UniqueTextures[hdrpItem.MaskTextureIndex].PreserveAlpha);

        var gltfItem = snap.Items[2];
        Assert.True(gltfItem.MaskTextureIndex >= 0);
        Assert.Equal(3, gltfItem.MaskPackingKind);

        var aoItem = snap.Items[3];
        Assert.True(aoItem.MaskTextureIndex >= 0);
        Assert.Equal(4, aoItem.MaskPackingKind);

        var toonItem = snap.Items[4];
        Assert.True(toonItem.IsToon);
        Assert.Equal(Scene3DShadingMode.ToonApproximation, toonItem.ShadingMode);

        var unlitItem = snap.Items[5];
        Assert.True(unlitItem.IsUnlit);
        Assert.Equal(Scene3DShadingMode.Unlit, unlitItem.ShadingMode);

        var fallbackItem = snap.Items[6];
        Assert.Equal(Scene3DShadingMode.BasicFallback, fallbackItem.ShadingMode);
        Assert.Equal(0L, fallbackItem.MaterialPathId);
        Assert.Equal(100L, fallbackItem.MeshPathId);

        // Also verify memory-less streaming assembler preserves the exact same classifications with zero retained Unity meshes!
        var streamedSnap = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
            mainAssetsManager: am,
            descriptor: null,
            alreadyLoadedRoots: roots,
            sceneTitle: "StreamedPbrStage",
            entireScene: true,
            targetSubtreeGameObjectPathId: 0,
            resolveDiskPathByFileName: _ => null,
            shouldPreserveMaterialTextureAlpha: (_, _) => false);

        Assert.NotNull(streamedSnap);
        Assert.Equal(7, streamedSnap!.Items.Count);
        Assert.Equal(4, streamedSnap.PbrItemCount);
        Assert.Equal(1, streamedSnap.ToonItemCount);
        Assert.Equal(1, streamedSnap.UnlitItemCount);
        Assert.Equal(1, streamedSnap.FallbackItemCount);
        Assert.Null(streamedSnap.UniqueMeshes[0].SourceMesh);
        Assert.Null(streamedSnap.DirectTexturesByIndex);
        Assert.Equal(1, streamedSnap.Items[0].MaskPackingKind);
        Assert.Equal(2, streamedSnap.Items[1].MaskPackingKind);
        Assert.True(streamedSnap.Items[0].IsDoubleSided);
        Assert.True(streamedSnap.Items[4].IsToon);
        Assert.Equal(401L, streamedSnap.Items[0].MaterialPathId);
        Assert.Equal(100L, streamedSnap.Items[0].MeshPathId);
    }

    [Fact]
    public void SqliteScene3DLayoutCache_RoundTrip_PreservesShadingModesCutoutDoubleSidedAndMeshIdsWithoutBreakingV4Blobs()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"AssetStudio_scene3d_pbr_cache_{Guid.NewGuid():N}");
        var cacheDir = Path.Combine(tempRoot, "cache");
        var projectDir = Path.Combine(tempRoot, "project");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "level0"), new byte[64]);

        try
        {
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var signature = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "2022.3.56f1", new List<AssetHandle>(), preserveSemanticRelations: false));

            var snap = new Scene3DPreviewSnapshot
            {
                SceneTitle = "CacheRoundtripStage",
                UniqueMeshes =
                [
                    new Scene3DUniqueMesh
                    {
                        MeshIndex = 0,
                        Name = "FoliageCard",
                        MeshSourceFileName = "CAB-meshes",
                        MeshPathId = 9001,
                        LocalMin = new System.Numerics.Vector3(-1f, -1f, -1f),
                        LocalMax = new System.Numerics.Vector3(1f, 1f, 1f)
                    }
                ],
                UniqueTextures =
                [
                    new Scene3DTextureRef(0, "CAB-tex#7001", PreserveAlpha: true)
                ],
                Items =
                [
                    new Scene3DRenderItem
                    {
                        Index = 0,
                        MeshIndex = 0,
                        TextureIndex = 0,
                        NormalTextureIndex = 0,
                        NormalScale = 1.4f,
                        MaskTextureIndex = 0,
                        MaskPackingKind = 2,
                        EmissionTextureIndex = 0,
                        Name = "CutoutLeaf",
                        HierarchyPath = "Root/Props/CutoutLeaf",
                        IsActive = true,
                        PreserveAlpha = true,
                        AlphaMode = (int)MaterialPbrAlphaMode.Mask,
                        IsDoubleSided = true,
                        IsToon = true,
                        ShadingMode = Scene3DShadingMode.ToonApproximation,
                        MaterialName = "Mat_Foliage",
                        ShaderName = "Universal Render Pipeline/Lit",
                        MaterialSourceFileName = "CAB-materials",
                        MaterialPathId = 777001L,
                        WorldMatrix = System.Numerics.Matrix4x4.Identity,
                        WorldMin = new System.Numerics.Vector3(-1f, -1f, -1f),
                        WorldMax = new System.Numerics.Vector3(1f, 1f, 1f),
                        GameObjectPathId = 1001,
                        SourceFileName = "CAB-level0"
                    },
                    new Scene3DRenderItem
                    {
                        Index = 1,
                        MeshIndex = 0,
                        TextureIndex = -1,
                        Name = "UnlitSign",
                        IsActive = true,
                        IsUnlit = true,
                        ShadingMode = Scene3DShadingMode.Unlit,
                        MaterialName = "Mat_Sign",
                        ShaderName = "Unlit/Texture",
                        MaterialSourceFileName = "CAB-materials",
                        MaterialPathId = 777002L,
                        WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(5f, 0f, 0f),
                        WorldMin = new System.Numerics.Vector3(4f, -1f, -1f),
                        WorldMax = new System.Numerics.Vector3(6f, 1f, 1f),
                        GameObjectPathId = 1002,
                        SourceFileName = "CAB-level0"
                    },
                    new Scene3DRenderItem
                    {
                        Index = 2,
                        MeshIndex = 0,
                        TextureIndex = -1,
                        Name = "FallbackBlock",
                        IsActive = true,
                        ShadingMode = Scene3DShadingMode.BasicFallback,
                        WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(10f, 0f, 0f),
                        WorldMin = new System.Numerics.Vector3(9f, -1f, -1f),
                        WorldMax = new System.Numerics.Vector3(11f, 1f, 1f),
                        GameObjectPathId = 1003,
                        SourceFileName = "CAB-level0"
                    }
                ],
                SceneLights =
                [
                    new Scene3DLightInfo(
                        "SunLight",
                        LightType.Directional,
                        new System.Numerics.Vector3(0.4f, -0.8f, 0.3f),
                        new System.Numerics.Vector3(1f, 0.95f, 0.85f),
                        1.25f,
                        0f,
                        true)
                ],
                BoundsMin = new System.Numerics.Vector3(-1f, -1f, -1f),
                BoundsMax = new System.Numerics.Vector3(11f, 1f, 1f),
                FocusBoundsMin = new System.Numerics.Vector3(-1f, -1f, -1f),
                FocusBoundsMax = new System.Numerics.Vector3(11f, 1f, 1f),
                RendererItemCount = 3
            };

            const string sceneKey = "file:CAB-level0";
            Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, sceneKey, snap));
            Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, sceneKey, out var loaded));
            Assert.NotNull(loaded);

            var hydrated = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(loaded!);
            Assert.Equal(3, hydrated.Items.Count);
            Assert.Equal(1, hydrated.ToonItemCount);
            Assert.Equal(1, hydrated.UnlitItemCount);
            Assert.Equal(1, hydrated.FallbackItemCount);

            Assert.True(hydrated.Items[0].IsDoubleSided);
            Assert.True(hydrated.Items[0].IsToon);
            Assert.Equal(Scene3DShadingMode.ToonApproximation, hydrated.Items[0].ShadingMode);
            Assert.Equal("Mat_Foliage", hydrated.Items[0].MaterialName);
            Assert.Equal("Universal Render Pipeline/Lit", hydrated.Items[0].ShaderName);
            Assert.Equal("CAB-materials", hydrated.Items[0].MaterialSourceFileName);
            Assert.Equal(777001L, hydrated.Items[0].MaterialPathId);
            Assert.Equal("Root/Props/CutoutLeaf", hydrated.Items[0].HierarchyPath);
            Assert.Equal(0, hydrated.Items[0].NormalTextureIndex);
            Assert.Equal(1.4f, hydrated.Items[0].NormalScale, 3);
            Assert.Equal(0, hydrated.Items[0].MaskTextureIndex);
            Assert.Equal(2, hydrated.Items[0].MaskPackingKind);
            Assert.Equal(0, hydrated.Items[0].EmissionTextureIndex);
            Assert.Equal("CAB-meshes", hydrated.Items[0].MeshSourceFileName);
            Assert.Equal(9001L, hydrated.Items[0].MeshPathId);
            Assert.Equal(1001L, hydrated.Items[0].GameObjectPathId);

            Assert.True(hydrated.Items[1].IsUnlit);
            Assert.Equal(Scene3DShadingMode.Unlit, hydrated.Items[1].ShadingMode);
            Assert.Equal("Mat_Sign", hydrated.Items[1].MaterialName);
            Assert.Equal(777002L, hydrated.Items[1].MaterialPathId);

            Assert.Equal(Scene3DShadingMode.BasicFallback, hydrated.Items[2].ShadingMode);

            Assert.Single(hydrated.SceneLights);
            Assert.Equal("SunLight", hydrated.SceneLights[0].Name);
            Assert.Equal(LightType.Directional, hydrated.SceneLights[0].Kind);
            Assert.Equal(1.25f, hydrated.SceneLights[0].Intensity, 3);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scene3DPreviewViewModel_SelectionAndShadingSummary_WorksPurelyHeadless()
    {
        var vm = new Scene3DPreviewViewModel();
        Scene3DRenderItem? focusedItem = null;
        Scene3DRenderItem? inspectedMesh = null;
        Scene3DRenderItem? inspectedMat = null;
        bool clearedFired = false;

        vm.FocusInHierarchyRequested += it => focusedItem = it;
        vm.InspectMeshRequested += it => inspectedMesh = it;
        vm.InspectMaterialRequested += it => inspectedMat = it;
        vm.SelectionCleared += () => clearedFired = true;

        var pbrItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            TextureIndex = 0,
            NormalTextureIndex = 1,
            MaskTextureIndex = 2,
            MaskPackingKind = 2,
            EmissionTextureIndex = 3,
            IsDoubleSided = true,
            ShadingMode = Scene3DShadingMode.PbrApproximation,
            Name = "HeroDoor",
            HierarchyPath = "Root/Hallway/HeroDoor",
            MaterialName = "Mat_MetalDoor",
            ShaderName = "HDRP/Lit",
            MaterialSourceFileName = "CAB-mats",
            MaterialPathId = 555,
            MeshSourceFileName = "CAB-meshes",
            MeshPathId = 777,
            GameObjectPathId = 999,
            SourceFileName = "CAB-scene"
        };
        var toonItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 0,
            IsToon = true,
            ShadingMode = Scene3DShadingMode.ToonApproximation,
            Name = "StylizedStatue"
        };
        var unlitItem = new Scene3DRenderItem
        {
            Index = 2,
            MeshIndex = 0,
            IsUnlit = true,
            ShadingMode = Scene3DShadingMode.Unlit,
            Name = "NeonPanel"
        };
        var fallbackItem = new Scene3DRenderItem
        {
            Index = 3,
            MeshIndex = 0,
            ShadingMode = Scene3DShadingMode.BasicFallback,
            Name = "GreyBlock"
        };

        var snap = new Scene3DPreviewSnapshot
        {
            SceneTitle = "HallwayScene",
            Items = [pbrItem, toonItem, unlitItem, fallbackItem]
        };

        vm.LoadSnapshot(snap);
        Assert.True(vm.HasShadingSummary);
        Assert.Equal("Shading: 1 PBR · 1 Toon · 1 Unlit · 1 Fallback", vm.ShadingSummaryText);
        Assert.False(vm.HasSelectedItem);
        Assert.False(vm.FocusSelectedInHierarchyCommand.CanExecute(null));
        Assert.False(vm.InspectSelectedMeshCommand.CanExecute(null));
        Assert.False(vm.InspectSelectedMaterialCommand.CanExecute(null));

        vm.SelectPickedItem(new Scene3DPickHit(pbrItem, 3.5f, System.Numerics.Vector3.Zero, UsedTriangleTest: true));
        Assert.True(vm.HasSelectedItem);
        Assert.Equal("HeroDoor", vm.SelectedItemName);
        Assert.Equal("Root/Hallway/HeroDoor", vm.SelectedItemHierarchyPath);
        Assert.Equal("Mat_MetalDoor (HDRP/Lit)", vm.SelectedItemMaterialSummary);
        Assert.Equal("PBR Approximation", vm.SelectedItemShadingModeBadge);
        Assert.Contains("NormalMap", vm.SelectedItemFeaturesText);
        Assert.Contains("MaskMap (HDRP)", vm.SelectedItemFeaturesText);
        Assert.Contains("EmissionMap", vm.SelectedItemFeaturesText);
        Assert.Contains("Double-Sided", vm.SelectedItemFeaturesText);
        Assert.True(vm.CanFocusSelectedInHierarchy);
        Assert.True(vm.CanInspectSelectedMesh);
        Assert.True(vm.CanInspectSelectedMaterial);

        vm.FocusSelectedInHierarchyCommand.Execute(null);
        vm.InspectSelectedMeshCommand.Execute(null);
        vm.InspectSelectedMaterialCommand.Execute(null);
        Assert.Same(pbrItem, focusedItem);
        Assert.Same(pbrItem, inspectedMesh);
        Assert.Same(pbrItem, inspectedMat);

        // Verify badge text for all remaining shading modes
        vm.SelectItem(toonItem);
        Assert.Equal("Toon Approximation", vm.SelectedItemShadingModeBadge);
        vm.SelectItem(unlitItem);
        Assert.Equal("Unlit", vm.SelectedItemShadingModeBadge);
        vm.SelectItem(fallbackItem);
        Assert.Equal("Basic Fallback", vm.SelectedItemShadingModeBadge);

        // Clear selection command raises SelectionCleared
        vm.ClearSelectionCommand.Execute(null);
        Assert.True(clearedFired);
        Assert.False(vm.HasSelectedItem);

        // Exiting scene mode clears selection cleanly
        vm.SelectItem(pbrItem);
        Assert.True(vm.HasSelectedItem);
        vm.ExitSceneModeCommand.Execute(null);
        Assert.False(vm.HasSelectedItem);
        Assert.False(vm.IsSceneModeActive);
    }
}
