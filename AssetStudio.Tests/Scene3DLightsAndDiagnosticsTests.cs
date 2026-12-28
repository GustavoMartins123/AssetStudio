#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using Avalonia.Input;
using Xunit;

namespace AssetStudio.Tests;

public sealed class Scene3DLightsAndDiagnosticsTests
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

    private static GameObject AddRenderedGameObject(
        SerializedFile sf,
        ref long nextPathId,
        string name,
        Mesh mesh,
        AssetStudio.Vector3 localPos)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = nextPathId++;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 0;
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
        mr.m_Materials = Array.Empty<PPtr<Material>>();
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

    private static GameObject AddLightGameObject(
        SerializedFile sf,
        ref long nextPathId,
        string name,
        LightType lightType,
        Color color,
        float intensity,
        float range,
        AssetStudio.Vector3 localPos,
        AssetStudio.Quaternion localRot,
        bool gameObjectActive = true,
        bool lightEnabled = true,
        Transform? parentTransform = null)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = nextPathId++;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = gameObjectActive;
        go.m_Layer = 0;
        sf.AddObject(go);

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = nextPathId++;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalPosition = localPos;
        tr.m_LocalRotation = localRot;
        tr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        tr.m_Father = parentTransform != null
            ? new PPtr<Transform>(0, parentTransform.m_PathID, sf)
            : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        sf.AddObject(tr);

        if (parentTransform != null)
        {
            var existingChildren = parentTransform.m_Children ?? Array.Empty<PPtr<Transform>>();
            var updated = new PPtr<Transform>[existingChildren.Length + 1];
            Array.Copy(existingChildren, updated, existingChildren.Length);
            updated[existingChildren.Length] = new PPtr<Transform>(0, tr.m_PathID, sf);
            parentTransform.m_Children = updated;
        }

        var light = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        light.assetsFile = sf;
        light.m_PathID = nextPathId++;
        light.type = ClassIDType.Light;
        light.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        light.m_Enabled = (byte)(lightEnabled ? 1 : 0);
        light.m_Type = lightType;
        light.m_Color = color;
        light.m_Intensity = intensity;
        light.m_Range = range;
        sf.AddObject(light);

        go.m_Transform = tr;
        go.m_Components = new[]
        {
            new PPtr<Component>(0, tr.m_PathID, sf),
            new PPtr<Component>(0, light.m_PathID, sf)
        };
        return go;
    }

    [Fact]
    public void ComputeEffectiveLighting_NoLights_FallsBackToStudioRig()
    {
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Array.Empty<Scene3DLightInfo>(), useSceneLights: true);

        Assert.False(lighting.UsingSceneLights);
        Assert.Contains("Studio Lighting", lighting.SummaryText);
        Assert.InRange(lighting.KeyLightDirection.Length(), 0.999f, 1.001f);
        Assert.InRange(lighting.FillLightDirection.Length(), 0.999f, 1.001f);
        Assert.True(lighting.KeyLightColor.Length() > 1f);
        Assert.True(lighting.AmbientColor.Length() > 0.1f);
    }

    [Fact]
    public void ComputeEffectiveLighting_DisabledOrZeroIntensityDirectionalOnly_FallsBackToStudioRig()
    {
        var lights = new[]
        {
            new Scene3DLightInfo("DisabledSun", LightType.Directional, new System.Numerics.Vector3(0f, -1f, 0f), System.Numerics.Vector3.One, 1.5f, 0f, IsEnabled: false),
            new Scene3DLightInfo("ZeroIntensitySun", LightType.Directional, new System.Numerics.Vector3(0f, -1f, 0f), System.Numerics.Vector3.One, 0f, 0f, IsEnabled: true),
            new Scene3DLightInfo("PointLamp", LightType.Point, new System.Numerics.Vector3(2f, 3f, 4f), System.Numerics.Vector3.One, 2.0f, 10f, IsEnabled: true)
        };

        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true);

        Assert.False(lighting.UsingSceneLights);
        Assert.Contains("Studio Lighting", lighting.SummaryText);
    }

    [Fact]
    public void ComputeEffectiveLighting_UseSceneLightsFalse_ForcesStudioRigEvenWhenDirectionalLightsExist()
    {
        var lights = new[]
        {
            new Scene3DLightInfo("BrightSun", LightType.Directional, System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0f, -1f, 1f)), new System.Numerics.Vector3(1f, 0.9f, 0.7f), 1.8f, 0f, IsEnabled: true)
        };

        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: false);

        Assert.False(lighting.UsingSceneLights);
        Assert.Equal("Studio Lighting", lighting.SummaryText);
    }

    [Fact]
    public void ComputeEffectiveLighting_SingleActiveDirectionalLight_NegatesForwardDirectionAndPreservesIntensity()
    {
        var forwardDir = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0.3f, -0.8f, 0.5f));
        var warmSun = new Scene3DLightInfo(
            Name: "WarmSun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: forwardDir,
            ColorRgb: new System.Numerics.Vector3(1.0f, 0.8f, 0.6f),
            Intensity: 4.0f,
            Range: 0f,
            IsEnabled: true);

        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([warmSun], useSceneLights: true);

        Assert.True(lighting.UsingSceneLights);
        Assert.Contains("WarmSun", lighting.SummaryText);
        // Surface-to-light vector must point opposite to the light's forward travel direction
        Assert.True(System.Numerics.Vector3.Dot(lighting.KeyLightDirection, -forwardDir) > 0.999f);
        Assert.Equal(4f, lighting.KeyLightColor.X, 3);
        Assert.Equal(3.2f, lighting.KeyLightColor.Y, 3);
        Assert.Equal(2.4f, lighting.KeyLightColor.Z, 3);
        // Derived fill and ambient keep shadowed surfaces readable
        Assert.InRange(lighting.FillLightDirection.Length(), 0.999f, 1.001f);
        Assert.True(lighting.FillLightColor.Length() > 0.2f);
        Assert.True(lighting.AmbientColor.X > 0.15f && lighting.AmbientColor.Y > 0.15f && lighting.AmbientColor.Z > 0.15f);

        var dimSun = warmSun with { Intensity = 0.05f };
        var dimLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([dimSun], useSceneLights: true);
        Assert.True(dimLighting.UsingSceneLights);
        Assert.Equal(dimSun.ColorRgb * dimSun.Intensity, dimLighting.KeyLightColor);

        var faintSun = warmSun with { Intensity = 0.005f };
        var faintLighting = Scene3DSceneBuilder.ComputeEffectiveLighting([faintSun], useSceneLights: true);
        Assert.True(faintLighting.UsingSceneLights);
        Assert.Equal(faintSun.ColorRgb * faintSun.Intensity, faintLighting.KeyLightColor);
    }

    [Fact]
    public void ComputeEffectiveLighting_MultipleDirectionalLights_PicksStrongestAsKeyAndSecondAsFill()
    {
        var weakDir = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(-1f, -0.2f, 0f));
        var strongDir = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0f, -1f, 0.2f));
        var fillDir = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0.6f, -0.4f, -0.6f));

        var lights = new[]
        {
            new Scene3DLightInfo("DimRed", LightType.Directional, weakDir, new System.Numerics.Vector3(1f, 0f, 0f), 1.0f, 0f, IsEnabled: true),
            new Scene3DLightInfo("MainSun", LightType.Directional, strongDir, new System.Numerics.Vector3(1f, 0.95f, 0.9f), 1.6f, 0f, IsEnabled: true),
            new Scene3DLightInfo("SkyBounce", LightType.Directional, fillDir, new System.Numerics.Vector3(0.5f, 0.7f, 1.0f), 1.2f, 0f, IsEnabled: true),
            new Scene3DLightInfo("DisabledStrong", LightType.Directional, weakDir, System.Numerics.Vector3.One, 10.0f, 0f, IsEnabled: false)
        };

        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true);

        Assert.True(lighting.UsingSceneLights);
        Assert.Contains("MainSun", lighting.SummaryText);
        Assert.Contains("+2 more", lighting.SummaryText);
        Assert.True(System.Numerics.Vector3.Dot(lighting.KeyLightDirection, -strongDir) > 0.999f);
        Assert.True(System.Numerics.Vector3.Dot(lighting.FillLightDirection, -fillDir) > 0.999f);
        Assert.Equal(0.30f, lighting.FillLightColor.X, 3);
        Assert.Equal(0.42f, lighting.FillLightColor.Y, 3);
        Assert.Equal(0.60f, lighting.FillLightColor.Z, 3);
    }

    [Fact]
    public void ComputeEffectiveLighting_DegenerateZeroDirection_FallsBackToSafeUnitDirection()
    {
        var badDirLight = new Scene3DLightInfo(
            Name: "BadDirSun",
            Kind: LightType.Directional,
            DirectionOrPositionRH: System.Numerics.Vector3.Zero,
            ColorRgb: System.Numerics.Vector3.One,
            Intensity: 1.0f,
            Range: 0f,
            IsEnabled: true);

        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([badDirLight], useSceneLights: true);

        Assert.True(lighting.UsingSceneLights);
        Assert.True(float.IsFinite(lighting.KeyLightDirection.X));
        Assert.InRange(lighting.KeyLightDirection.Length(), 0.999f, 1.001f);
    }

    [Fact]
    public void Scene3DBuilder_BuildFromRootGameObjects_ExtractsLightsInRightHandedSpaceCapsAt16AndRetainsZeroUnityLights()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-light-scene");
        var cube = CreateUnitCubeMesh(sf, 100, "StageCube");
        long nextId = 200;

        // Rotate directional light +45 deg around X in Unity LH space: +Z forward tilts downward to (0, -sin45, cos45).
        float halfAngle = MathF.PI / 8f; // 22.5 deg -> 45 deg rotation
        var pitchDown45 = new AssetStudio.Quaternion(MathF.Sin(halfAngle), 0f, 0f, MathF.Cos(halfAngle));

        // Inactive parent hierarchy to verify effectiveActive propagation
        var inactiveRoot = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        inactiveRoot.assetsFile = sf;
        inactiveRoot.m_PathID = nextId++;
        inactiveRoot.type = ClassIDType.GameObject;
        inactiveRoot.m_Name = "InactiveGroup";
        inactiveRoot.m_IsActive = false;
        sf.AddObject(inactiveRoot);

        var inactiveTr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        inactiveTr.assetsFile = sf;
        inactiveTr.m_PathID = nextId++;
        inactiveTr.type = ClassIDType.Transform;
        inactiveTr.m_GameObject = new PPtr<GameObject>(0, inactiveRoot.m_PathID, sf);
        inactiveTr.m_LocalPosition = new AssetStudio.Vector3(0f, 0f, 0f);
        inactiveTr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
        inactiveTr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        inactiveTr.m_Father = new PPtr<Transform>(0, 0, sf);
        inactiveTr.m_Children = Array.Empty<PPtr<Transform>>();
        sf.AddObject(inactiveTr);
        inactiveRoot.m_Transform = inactiveTr;
        inactiveRoot.m_Components = new[] { new PPtr<Component>(0, inactiveTr.m_PathID, sf) };

        _ = AddLightGameObject(
            sf, ref nextId, "InactiveParentSun", LightType.Directional,
            new Color(1f, 1f, 1f, 1f), 5.0f, 0f,
            new AssetStudio.Vector3(0f, 0f, 0f), pitchDown45,
            gameObjectActive: true, lightEnabled: true, parentTransform: inactiveTr);

        var sunGo = AddLightGameObject(
            sf, ref nextId, "PrimarySun", LightType.Directional,
            new Color(1f, 0.92f, 0.80f, 1f), 1.4f, 0f,
            new AssetStudio.Vector3(0f, 10f, 0f), pitchDown45);

        var pointGo = AddLightGameObject(
            sf, ref nextId, "AccentLamp", LightType.Point,
            new Color(0.2f, 0.6f, 1.0f, 1f), 2.2f, 15f,
            new AssetStudio.Vector3(10f, 4f, -6f), new AssetStudio.Quaternion(0f, 0f, 0f, 1f));

        var roots = new List<GameObject>
        {
            AddRenderedGameObject(sf, ref nextId, "FloorCube", cube, new AssetStudio.Vector3(0f, 0f, 0f)),
            inactiveRoot,
            sunGo,
            pointGo
        };

        // Add extra point lights beyond legacy 64-light threshold to verify all lights are preserved in priority order.
        const int extraPointCount = 70;
        for (int i = 0; i < extraPointCount; i++)
        {
            roots.Add(AddLightGameObject(
                sf, ref nextId, $"ExtraPoint_{i:D2}", LightType.Point,
                new Color(0.5f, 0.5f, 0.5f, 1f), 0.5f + i * 0.05f, 5f,
                new AssetStudio.Vector3(i, 2f, 0f), new AssetStudio.Quaternion(0f, 0f, 0f, 1f)));
        }

        var snapshot = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "LitStage");

        Assert.Equal(3 + extraPointCount, snapshot.SceneLights.Count);
        var primary = snapshot.SceneLights[0];
        Assert.Equal("PrimarySun", primary.Name);
        Assert.Equal(LightType.Directional, primary.Kind);
        Assert.True(primary.IsEnabled);
        Assert.Equal(1.4f, primary.Intensity, 3);
        Assert.Equal(0f, primary.DirectionOrPositionRH.X, 3);
        Assert.Equal(-MathF.Sqrt(0.5f), primary.DirectionOrPositionRH.Y, 3);
        Assert.Equal(MathF.Sqrt(0.5f), primary.DirectionOrPositionRH.Z, 3);

        Assert.Equal("AccentLamp", snapshot.SceneLights[1].Name);
        for (int i = 2; i < 2 + extraPointCount; i++)
        {
            var prev = snapshot.SceneLights[i - 1];
            var curr = snapshot.SceneLights[i];
            Assert.True(curr.IsEnabled);
            float prevScore = prev.Intensity * MathF.Max(1f, prev.Range);
            float currScore = curr.Intensity * MathF.Max(1f, curr.Range);
            Assert.True(prevScore >= currScore, $"Light '{prev.Name}' ({prevScore}) should precede '{curr.Name}' ({currScore}).");
        }

        // AccentLamp position converted from LH (10, 4, -6) to RH (-10, 4, -6)
        var accent = snapshot.SceneLights.First(l => l.Name == "AccentLamp");
        Assert.Equal(LightType.Point, accent.Kind);
        Assert.True(accent.IsEnabled);
        Assert.Equal(15f, accent.Range, 3);
        Assert.Equal(new System.Numerics.Vector3(-10f, 4f, -6f), accent.DirectionOrPositionRH);

        // Inactive parent light must NOT displace enabled directional/point lights and remains marked disabled at the end
        var inactiveSun = Assert.Single(snapshot.SceneLights, l => l.Name == "InactiveParentSun");
        Assert.False(inactiveSun.IsEnabled);
        Assert.Equal("InactiveParentSun", snapshot.SceneLights[^1].Name);

        // Verify zero Unity Light references exist on Scene3DPreviewSnapshot or Scene3DLightInfo types
        var snapshotFieldsAndProps = typeof(Scene3DPreviewSnapshot)
            .GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.DoesNotContain(snapshotFieldsAndProps, m =>
            (m is FieldInfo f && f.FieldType == typeof(Light))
            || (m is PropertyInfo p && p.PropertyType == typeof(Light)));
        var lightInfoFieldsAndProps = typeof(Scene3DLightInfo)
            .GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.DoesNotContain(lightInfoFieldsAndProps, m =>
            (m is FieldInfo f && typeof(AssetStudio.Object).IsAssignableFrom(f.FieldType))
            || (m is PropertyInfo p && typeof(AssetStudio.Object).IsAssignableFrom(p.PropertyType)));
    }

    [Fact]
    public void Scene3DStreamingSceneAssembler_IncludesLightInWaveAAndExtractsSceneLightsMemoryLess()
    {
        var waveATypes = Scene3DStreamingSceneAssembler.CreateWaveASceneGraphTypes();
        Assert.Contains(ClassIDType.Light, waveATypes);

        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-stream-lights");
        var cube = CreateUnitCubeMesh(sf, 100, "StreamCube");
        long nextId = 300;

        // Rotate +90 deg around Y in Unity LH space: +Z forward becomes +X in Unity LH -> -X in RH!
        float halfY = MathF.PI / 4f;
        var yaw90 = new AssetStudio.Quaternion(0f, MathF.Sin(halfY), 0f, MathF.Cos(halfY));

        var sunGo = AddLightGameObject(
            sf, ref nextId, "StreamSun", LightType.Directional,
            new Color(0.95f, 0.90f, 0.85f, 1f), 1.25f, 0f,
            new AssetStudio.Vector3(0f, 5f, 0f), yaw90);
        var pointGo = AddLightGameObject(
            sf, ref nextId, "StreamTorch", LightType.Point,
            new Color(1.0f, 0.5f, 0.1f, 1f), 1.8f, 8f,
            new AssetStudio.Vector3(4f, 2f, 3f), new AssetStudio.Quaternion(0f, 0f, 0f, 1f));
        var cubeGo = AddRenderedGameObject(sf, ref nextId, "StageFloor", cube, new AssetStudio.Vector3(0f, 0f, 0f));

        var streamedSnap = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
            mainAssetsManager: am,
            descriptor: null,
            alreadyLoadedRoots: [cubeGo, sunGo, pointGo],
            sceneTitle: "StreamedLitStage",
            entireScene: true,
            targetSubtreeGameObjectPathId: 0,
            resolveDiskPathByFileName: _ => null,
            shouldPreserveMaterialTextureAlpha: (_, _) => false);

        Assert.NotNull(streamedSnap);
        Assert.Equal(2, streamedSnap!.SceneLights.Count);
        Assert.Null(streamedSnap.UniqueMeshes[0].SourceMesh);
        Assert.Null(streamedSnap.DirectTexturesByIndex);

        var sun = streamedSnap.SceneLights[0];
        Assert.Equal("StreamSun", sun.Name);
        Assert.Equal(LightType.Directional, sun.Kind);
        Assert.True(sun.IsEnabled);
        Assert.Equal(-1f, sun.DirectionOrPositionRH.X, 3);
        Assert.Equal(0f, sun.DirectionOrPositionRH.Y, 3);
        Assert.Equal(0f, sun.DirectionOrPositionRH.Z, 3);

        var torch = streamedSnap.SceneLights[1];
        Assert.Equal("StreamTorch", torch.Name);
        Assert.Equal(LightType.Point, torch.Kind);
        Assert.Equal(new System.Numerics.Vector3(-4f, 2f, 3f), torch.DirectionOrPositionRH);

        // Light-only scene (no renderers/colliders) still extracts SceneLights cleanly
        var lightOnlySnap = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
            mainAssetsManager: am,
            descriptor: null,
            alreadyLoadedRoots: [sunGo],
            sceneTitle: "LightOnlyStage",
            entireScene: true,
            targetSubtreeGameObjectPathId: 0,
            resolveDiskPathByFileName: _ => null,
            shouldPreserveMaterialTextureAlpha: (_, _) => false);

        Assert.NotNull(lightOnlySnap);
        Assert.Single(lightOnlySnap!.SceneLights);
        Assert.Equal("StreamSun", lightOnlySnap.SceneLights[0].Name);
    }

    [Fact]
    public void Scene3DDisplayMode_EnumValuesAndFragmentShaderSource_SupportAllModesAndLightingUniforms()
    {
        Assert.Equal(0, (int)Scene3DDisplayMode.LitPbr);
        Assert.Equal(1, (int)Scene3DDisplayMode.AlbedoOnly);
        Assert.Equal(2, (int)Scene3DDisplayMode.Wireframe);
        Assert.Equal(3, (int)Scene3DDisplayMode.Normals);
        Assert.Equal(4, (int)Scene3DDisplayMode.ShadingHeatmap);

        string fs = MeshPreviewControl.Scene3DPbrFragmentShaderSource;
        Assert.False(string.IsNullOrWhiteSpace(fs));

        // Scene lighting & diagnostic uniforms
        Assert.Contains("uniform int uDisplayMode;", fs);
        Assert.Contains("uniform int uShadingMode;", fs);
        Assert.Contains("uniform vec3 uKeyLightDir;", fs);
        Assert.Contains("uniform vec3 uKeyLightColor;", fs);
        Assert.Contains("uniform vec3 uFillLightDir;", fs);
        Assert.Contains("uniform vec3 uFillLightColor;", fs);
        Assert.Contains("uniform vec3 uAmbientColor;", fs);

        // All 5 display mode branches (0=default LitPbr fallthrough, 1=AlbedoOnly, 2=Wireframe, 3=Normals, 4=ShadingHeatmap)
        Assert.Contains("if (uDisplayMode == 1)", fs);
        Assert.Contains("if (uDisplayMode == 2)", fs);
        Assert.Contains("if (uDisplayMode == 3)", fs);
        Assert.Contains("if (uDisplayMode == 4)", fs);

        // ShadingHeatmap covers all 4 Scene3DShadingMode values (0 default, 1 Toon, 2 Unlit, 3 BasicFallback)
        Assert.Contains("if (uShadingMode == 1)", fs);
        Assert.Contains("else if (uShadingMode == 2)", fs);
        Assert.Contains("else if (uShadingMode == 3)", fs);
        Assert.Contains("N * 0.5 + 0.5", fs);
    }

    [Fact]
    public void MeshPreviewControl_DisplayModeSettersAndHiddenTabSuspend_PreserveScene3DState()
    {
        // The control initializes its picking and upload owners without opening a native window.
        var control = new MeshPreviewControl();
        var displayPick = control.PickSession.Begin();
        var pressedKeys = new HashSet<Key> { Key.W, Key.D };
        var dummySnapshot = new Scene3DPreviewSnapshot { SceneTitle = "PersistentStage" };

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MeshPreviewControl).GetField("pressedFlyKeys", flags)!.SetValue(control, pressedKeys);
        typeof(MeshPreviewControl).GetField("flyShiftHeld", flags)!.SetValue(control, true);
        typeof(MeshPreviewControl).GetField("_scene3DUseSceneLights", flags)!.SetValue(control, true);

        // Setters update state cleanly when not rendering yet
        Assert.Equal(Scene3DDisplayMode.LitPbr, control.Scene3DDisplayMode);
        Assert.True(control.Scene3DUseSceneLights);
        control.SetScene3DDisplayMode(Scene3DDisplayMode.ShadingHeatmap);
        Assert.True(displayPick.Token.IsCancellationRequested);
        control.SetScene3DUseSceneLights(false);
        Assert.Equal(Scene3DDisplayMode.ShadingHeatmap, control.Scene3DDisplayMode);
        Assert.False(control.Scene3DUseSceneLights);

        // Simulate active Scene 3D session and verify SuspendScene3DForHiddenTab clears held keys without dropping scene state
        typeof(MeshPreviewControl).GetField("isScene3DMode", flags)!.SetValue(control, true);
        typeof(MeshPreviewControl).GetField("activeSceneSnapshot", flags)!.SetValue(control, dummySnapshot);
        typeof(MeshPreviewControl).GetField("scene3DSelectedItemIndex", flags)!.SetValue(control, 7);
        typeof(MeshPreviewControl).GetField("scene3DPointerDownLeft", flags)!.SetValue(control, true);

        var hidePick = control.PickSession.Begin();
        control.SuspendScene3DForHiddenTab();

        Assert.True(hidePick.Token.IsCancellationRequested);
        Assert.True(control.IsScene3DSuspendedByHiddenTab);
        Assert.Empty(pressedKeys);
        Assert.False((bool)typeof(MeshPreviewControl).GetField("flyShiftHeld", flags)!.GetValue(control)!);
        Assert.False((bool)typeof(MeshPreviewControl).GetField("scene3DPointerDownLeft", flags)!.GetValue(control)!);
        Assert.True((bool)typeof(MeshPreviewControl).GetField("isScene3DMode", flags)!.GetValue(control)!);
        Assert.Same(dummySnapshot, typeof(MeshPreviewControl).GetField("activeSceneSnapshot", flags)!.GetValue(control));
        Assert.Equal(7, (int)typeof(MeshPreviewControl).GetField("scene3DSelectedItemIndex", flags)!.GetValue(control)!);
    }
}
