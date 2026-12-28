#nullable enable
using System;
using AssetStudio.Avalonia.Services.Viewport;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Microsoft.Data.Sqlite;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class LodGroupSceneSupportTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static SerializedFile CreateSyntheticSerializedFile(
        AssetsManager manager,
        string fileName,
        string unityVersion = "2022.3.40f1",
        BuildTarget platform = BuildTarget.StandaloneWindows64,
        SerializedFileFormatVersion formatVersion = SerializedFileFormatVersion.LargeFilesSupport)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = fileName;
        sf.reader = new FileReader(fileName, new MemoryStream());
        sf.header = new SerializedFileHeader { m_Version = formatVersion };
        sf.m_TargetPlatform = platform;
        sf.SetVersion(unityVersion);
        sf.m_Objects = new List<ObjectInfo>();
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = new List<FileIdentifier>();
        typeof(SerializedFile).GetField("objectCollectionLock", PrivateInstance)?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType classId)
        where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = classId;
        obj.version = sf.version;
        obj.platform = sf.m_TargetPlatform;
        sf.Objects.Add(obj);
        sf.ObjectsDic[pathId] = obj;
        return obj;
    }

    private static Mesh CreateSyntheticUnitMesh(SerializedFile sf, long pathId, string name, float halfExtent = 0.5f)
    {
        var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
        mesh.m_Name = name;
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = new[]
        {
            -halfExtent, 0f, 0f,
            halfExtent, 0f, 0f,
            0f, halfExtent * 2f, 0f
        };
        mesh.m_Normals = new[]
        {
            0f, 0f, 1f,
            0f, 0f, 1f,
            0f, 0f, 1f
        };
        mesh.m_Indices = new List<uint> { 0, 1, 2 };
        mesh.m_SubMeshes = new[]
        {
            new SubMesh
            {
                firstByte = 0,
                indexCount = 3,
                topology = GfxPrimitiveType.Triangles,
                firstVertex = 0,
                vertexCount = 3
            }
        };
        typeof(Mesh).GetField("m_DataProcessed", PrivateInstance)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", PrivateInstance)?.SetValue(mesh, new object());
        return mesh;
    }

    private static (GameObject Go, Transform Tr, MeshRenderer Mr) CreateRendererNode(
        SerializedFile sf,
        ref long nextPathId,
        string name,
        Mesh mesh,
        Transform? parent = null,
        Vector3? localPos = null,
        Vector3? localScale = null,
        byte castShadows = Renderer.ShadowCastingModeOn)
    {
        var go = CreateSyntheticObject<GameObject>(sf, nextPathId++, ClassIDType.GameObject);
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 0;

        var tr = CreateSyntheticObject<Transform>(sf, nextPathId++, ClassIDType.Transform);
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalPosition = localPos ?? Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = localScale ?? new Vector3(1f, 1f, 1f);
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, sf) : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();

        var mf = CreateSyntheticObject<MeshFilter>(sf, nextPathId++, ClassIDType.MeshFilter);
        mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);

        var mr = CreateSyntheticObject<MeshRenderer>(sf, nextPathId++, ClassIDType.MeshRenderer);
        mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mr.m_Enabled = true;
        mr.m_CastShadows = castShadows;
        mr.m_ReceiveShadows = 1;
        mr.m_Materials = Array.Empty<PPtr<Material>>();
        mr.m_LightmapIndex = 0xFFFF;
        mr.m_LightmapIndexDynamic = 0xFFFF;
        mr.m_RenderingLayerMask = 1;

        go.m_Transform = tr;
        go.m_MeshFilter = mf;
        go.m_MeshRenderer = mr;
        go.m_Components = new[]
        {
            new PPtr<Component>(0, tr.m_PathID, sf),
            new PPtr<Component>(0, mf.m_PathID, sf),
            new PPtr<Component>(0, mr.m_PathID, sf)
        };
        return (go, tr, mr);
    }

    private static TypeTree BuildLodGroupTypeTree(
        bool includeLastLodIsBillboard,
        bool includeFadeFields = true,
        bool includeExtraCustomField = false,
        bool use64BitPathId = true)
    {
        string pathIdType = use64BitPathId ? "SInt64" : "int";
        var nodes = new List<TypeTreeNode>
        {
            new("LODGroup", "Base", 0, align: false),
            new("PPtr<GameObject>", "m_GameObject", 1, align: false),
            new("int", "m_FileID", 2, align: false),
            new(pathIdType, "m_PathID", 2, align: false),
            new("Vector3f", "m_LocalReferencePoint", 1, align: false),
            new("float", "x", 2, align: false),
            new("float", "y", 2, align: false),
            new("float", "z", 2, align: false),
            new("float", "m_Size", 1, align: false)
        };

        if (includeFadeFields)
        {
            nodes.Add(new TypeTreeNode("int", "m_FadeMode", 1, align: false));
            nodes.Add(new TypeTreeNode("bool", "m_AnimateCrossFading", 1, align: !includeLastLodIsBillboard));
            if (includeLastLodIsBillboard)
            {
                nodes.Add(new TypeTreeNode("bool", "m_LastLODIsBillboard", 1, align: true));
            }
        }

        if (includeExtraCustomField)
        {
            nodes.Add(new TypeTreeNode("float", "m_CustomExtraBias", 1, align: false));
        }

        nodes.Add(new TypeTreeNode("vector", "m_LODs", 1, align: false));
        nodes.Add(new TypeTreeNode("Array", "Array", 2, align: false) { m_TypeFlags = 1 });
        nodes.Add(new TypeTreeNode("int", "size", 3, align: false));
        nodes.Add(new TypeTreeNode("LOD", "data", 3, align: false));
        nodes.Add(new TypeTreeNode("float", "screenRelativeHeight", 4, align: false));
        if (includeFadeFields)
        {
            nodes.Add(new TypeTreeNode("float", "fadeTransitionWidth", 4, align: false));
        }
        nodes.Add(new TypeTreeNode("vector", "renderers", 4, align: false));
        nodes.Add(new TypeTreeNode("Array", "Array", 5, align: false) { m_TypeFlags = 1 });
        nodes.Add(new TypeTreeNode("int", "size", 6, align: false));
        nodes.Add(new TypeTreeNode("LODRenderer", "data", 6, align: false));
        nodes.Add(new TypeTreeNode("PPtr<Renderer>", "renderer", 7, align: false));
        nodes.Add(new TypeTreeNode("int", "m_FileID", 8, align: false));
        nodes.Add(new TypeTreeNode(pathIdType, "m_PathID", 8, align: false));

        nodes.Add(new TypeTreeNode("bool", "m_Enabled", 1, align: true));
        return new TypeTree { m_Nodes = nodes };
    }

    private static byte[] SerializeLodGroupBinary(
        long gameObjectPathId,
        Vector3 localRefPoint,
        float size,
        int fadeMode,
        bool animateCrossFading,
        bool lastLodIsBillboard,
        bool includeFadeFields,
        bool includeLastLodIsBillboard,
        bool includeExtraCustomField,
        (float ScreenHeight, float FadeWidth, (int FileId, long PathId)[] Renderers)[] lods,
        bool enabled)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // Component.m_GameObject
        bw.Write(0);
        bw.Write(gameObjectPathId);

        // m_LocalReferencePoint + m_Size
        bw.Write(localRefPoint.X);
        bw.Write(localRefPoint.Y);
        bw.Write(localRefPoint.Z);
        bw.Write(size);

        if (includeFadeFields)
        {
            bw.Write(fadeMode);
            bw.Write(animateCrossFading);
            if (includeLastLodIsBillboard)
            {
                bw.Write(lastLodIsBillboard);
            }
            while ((ms.Position & 3) != 0)
            {
                bw.Write((byte)0);
            }
        }

        if (includeExtraCustomField)
        {
            bw.Write(1.75f);
        }

        bw.Write(lods.Length);
        foreach (var lod in lods)
        {
            bw.Write(lod.ScreenHeight);
            if (includeFadeFields)
            {
                bw.Write(lod.FadeWidth);
            }

            bw.Write(lod.Renderers.Length);
            foreach (var (fileId, pathId) in lod.Renderers)
            {
                bw.Write(fileId);
                bw.Write(pathId);
            }
        }

        bw.Write(enabled);
        while ((ms.Position & 3) != 0)
        {
            bw.Write((byte)0);
        }

        return ms.ToArray();
    }

    private static LODGroup ReadLodGroupFromBytes(
        SerializedFile sf,
        byte[] payload,
        SerializedType? serializedType,
        long pathId = 5001)
    {
        var ms = new MemoryStream(payload, writable: false);
        var fileReader = new FileReader(sf.fileName, ms) { Endian = EndianType.LittleEndian };
        var objInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)payload.Length,
            classID = (int)ClassIDType.LODGroup,
            m_PathID = pathId,
            serializedType = serializedType
        };
        var reader = new ObjectReader(fileReader, sf, objInfo);
        return new LODGroup(reader);
    }

    [Theory]
    [InlineData("5.6.7f1", false)]
    [InlineData("2018.3.0f1", true)]
    [InlineData("2022.3.40f1", true)]
    [InlineData("6000.0.10f1", true)]
    public void LodGroupFastBinaryReader_MatchesTypeTreeAcrossUnityVersions_AndFallsBackForNonStandardSchema(
        string unityVersion,
        bool hasLastLodIsBillboard)
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "level0", unityVersion);

        var expectedRef = new Vector3(1.5f, -2.25f, 3.75f);
        const float expectedSize = 12.5f;
        const int expectedFadeMode = 1;
        const bool expectedAnimate = true;
        bool expectedBillboard = hasLastLodIsBillboard;
        const bool expectedEnabled = false;
        var expectedLods = new[]
        {
            (0.60f, 0.10f, new[] { (0, 1001L), (0, 1002L) }),
            (0.25f, 0.15f, Array.Empty<(int, long)>()),
            (0.05f, 0.20f, new[] { (1, 2003L) })
        };

        byte[] standardBytes = SerializeLodGroupBinary(
            gameObjectPathId: 42,
            localRefPoint: expectedRef,
            size: expectedSize,
            fadeMode: expectedFadeMode,
            animateCrossFading: expectedAnimate,
            lastLodIsBillboard: expectedBillboard,
            includeFadeFields: true,
            includeLastLodIsBillboard: hasLastLodIsBillboard,
            includeExtraCustomField: false,
            lods: expectedLods,
            enabled: expectedEnabled);

        var standardTypeTree = BuildLodGroupTypeTree(
            includeLastLodIsBillboard: hasLastLodIsBillboard,
            includeFadeFields: true,
            includeExtraCustomField: false);
        var standardSerializedType = new SerializedType
        {
            classID = (int)ClassIDType.LODGroup,
            m_Type = standardTypeTree
        };

        // 1) Standard TypeTree hits the cached fast binary path (repeated reads reuse cached schema).
        var fastFirst = ReadLodGroupFromBytes(sf, standardBytes, standardSerializedType, pathId: 5001);
        var fastSecond = ReadLodGroupFromBytes(sf, standardBytes, standardSerializedType, pathId: 5002);
        Assert.True(fastFirst.UsedFastBinaryReader);
        Assert.True(fastSecond.UsedFastBinaryReader);
        Assert.False(fastFirst.IsTruncated);

        // 2) Compare against TypeTreeHelper.ReadType directly to guarantee exact field parity.
        using (var ms = new MemoryStream(standardBytes, writable: false))
        {
            var fr = new FileReader(sf.fileName, ms) { Endian = EndianType.LittleEndian };
            var ttReader = new ObjectReader(fr, sf, new ObjectInfo
            {
                byteStart = 0,
                byteSize = (uint)standardBytes.Length,
                classID = (int)ClassIDType.LODGroup,
                m_PathID = 5001,
                serializedType = standardSerializedType
            });
            var ttDict = TypeTreeHelper.ReadType(standardTypeTree, ttReader);
            Assert.NotNull(ttDict);
            Assert.Equal(expectedSize, Convert.ToSingle(ttDict["m_Size"]));
            Assert.Equal(expectedFadeMode, Convert.ToInt32(ttDict["m_FadeMode"]));
            Assert.Equal(expectedAnimate, Convert.ToBoolean(ttDict["m_AnimateCrossFading"]));
            Assert.Equal(expectedEnabled, Convert.ToBoolean(ttDict["m_Enabled"]));
        }

        // 3) Stripped TypeTree (null SerializedType) also uses fast binary path with exact parity.
        var stripped = ReadLodGroupFromBytes(sf, standardBytes, serializedType: null, pathId: 5003);
        Assert.True(stripped.UsedFastBinaryReader);
        Assert.False(stripped.IsTruncated);

        foreach (var parsed in new[] { fastFirst, fastSecond, stripped })
        {
            Assert.Equal(42L, parsed.m_GameObject.m_PathID);
            Assert.Equal(expectedRef.X, parsed.m_LocalReferencePoint.X);
            Assert.Equal(expectedRef.Y, parsed.m_LocalReferencePoint.Y);
            Assert.Equal(expectedRef.Z, parsed.m_LocalReferencePoint.Z);
            Assert.Equal(expectedSize, parsed.m_Size);
            Assert.Equal(expectedFadeMode, parsed.m_FadeMode);
            Assert.Equal(expectedAnimate, parsed.m_AnimateCrossFading);
            Assert.Equal(expectedBillboard, parsed.m_LastLODIsBillboard);
            Assert.Equal(expectedEnabled, parsed.m_Enabled);
            Assert.Equal(3, parsed.m_LODs.Length);
            Assert.Equal(0.60f, parsed.m_LODs[0].screenRelativeHeight);
            Assert.Equal(0.10f, parsed.m_LODs[0].fadeTransitionWidth);
            Assert.Equal(2, parsed.m_LODs[0].renderers.Length);
            Assert.Equal(1001L, parsed.m_LODs[0].renderers[0].m_PathID);
            Assert.Equal(1002L, parsed.m_LODs[0].renderers[1].m_PathID);
            Assert.Empty(parsed.m_LODs[1].renderers);
            Assert.Single(parsed.m_LODs[2].renderers);
            Assert.Equal(1, parsed.m_LODs[2].renderers[0].m_FileID);
            Assert.Equal(2003L, parsed.m_LODs[2].renderers[0].m_PathID);
        }

        // 4) Non-standard future schema (extra custom field) falls back transparently to TryReadFromTypeTree.
        byte[] customBytes = SerializeLodGroupBinary(
            gameObjectPathId: 42,
            localRefPoint: expectedRef,
            size: expectedSize,
            fadeMode: expectedFadeMode,
            animateCrossFading: expectedAnimate,
            lastLodIsBillboard: expectedBillboard,
            includeFadeFields: true,
            includeLastLodIsBillboard: hasLastLodIsBillboard,
            includeExtraCustomField: true,
            lods: expectedLods,
            enabled: true);
        var customSerializedType = new SerializedType
        {
            classID = (int)ClassIDType.LODGroup,
            m_Type = BuildLodGroupTypeTree(
                includeLastLodIsBillboard: hasLastLodIsBillboard,
                includeFadeFields: true,
                includeExtraCustomField: true)
        };

        var fallback = ReadLodGroupFromBytes(sf, customBytes, customSerializedType, pathId: 5004);
        Assert.False(fallback.UsedFastBinaryReader);
        Assert.False(fallback.IsTruncated);
        Assert.Equal(expectedSize, fallback.m_Size);
        Assert.Equal(expectedFadeMode, fallback.m_FadeMode);
        Assert.True(fallback.m_Enabled);
        Assert.Equal(3, fallback.m_LODs.Length);
        Assert.Equal(2003L, fallback.m_LODs[2].renderers[0].m_PathID);
    }

    [Fact]
    public void ExtractSceneLodGroups_AndCullingAccelerator_HandleDistanceOrthoEmptyLod0SharedAndDisabled()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-lod-scene");
        long nextId = 100;

        var mesh = CreateSyntheticUnitMesh(sf, nextId++, "UnitTri");

        // Group A: enabled, non-uniform scale (2, 5, 3), local ref (1, 0, 0) at LH pos (10, 0, 0)
        // => worldLH ref = (10 + 1*2, 0, 0) = (12, 0, 0) => worldRH ref = (-12, 0, 0), WorldSize = 2 * 5 = 10.
        var groupAGo = CreateSyntheticObject<GameObject>(sf, nextId++, ClassIDType.GameObject);
        groupAGo.m_Name = "Prop_GroupA";
        groupAGo.m_IsActive = true;
        var groupATr = CreateSyntheticObject<Transform>(sf, nextId++, ClassIDType.Transform);
        groupATr.m_GameObject = new PPtr<GameObject>(0, groupAGo.m_PathID, sf);
        groupATr.m_LocalPosition = new Vector3(10f, 0f, 0f);
        groupATr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        groupATr.m_LocalScale = new Vector3(2f, 5f, 3f);
        groupATr.m_Father = new PPtr<Transform>(0, 0, sf);

        var (lod0Go, lod0Tr, lod0Mr) = CreateRendererNode(sf, ref nextId, "Prop_LOD0", mesh, groupATr);
        var (lod1Go, lod1Tr, lod1Mr) = CreateRendererNode(sf, ref nextId, "Prop_LOD1", mesh, groupATr);
        var (lod2Go, lod2Tr, lod2Mr) = CreateRendererNode(sf, ref nextId, "Prop_LOD2", mesh, groupATr);
        var (sharedGo, sharedTr, sharedMr) = CreateRendererNode(sf, ref nextId, "Prop_Shared01", mesh, groupATr);
        groupATr.m_Children = new[]
        {
            new PPtr<Transform>(0, lod0Tr.m_PathID, sf),
            new PPtr<Transform>(0, lod1Tr.m_PathID, sf),
            new PPtr<Transform>(0, lod2Tr.m_PathID, sf),
            new PPtr<Transform>(0, sharedTr.m_PathID, sf)
        };

        var lodGroupA = CreateSyntheticObject<LODGroup>(sf, nextId++, ClassIDType.LODGroup);
        lodGroupA.m_GameObject = new PPtr<GameObject>(0, groupAGo.m_PathID, sf);
        lodGroupA.m_LocalReferencePoint = new Vector3(1f, 0f, 0f);
        lodGroupA.m_Size = 2f;
        lodGroupA.m_FadeMode = 1;
        lodGroupA.m_Enabled = true;
        lodGroupA.m_LODs = new[]
        {
            new LOD { screenRelativeHeight = 0.60f, renderers = new[] { new PPtr<Renderer>(0, lod0Mr.m_PathID, sf), new PPtr<Renderer>(0, sharedMr.m_PathID, sf) } },
            new LOD { screenRelativeHeight = 0.25f, renderers = new[] { new PPtr<Renderer>(0, lod1Mr.m_PathID, sf), new PPtr<Renderer>(0, sharedMr.m_PathID, sf) } },
            new LOD { screenRelativeHeight = 0.05f, renderers = new[] { new PPtr<Renderer>(0, lod2Mr.m_PathID, sf) } }
        };
        groupAGo.m_Transform = groupATr;
        groupAGo.m_Components = new[]
        {
            new PPtr<Component>(0, groupATr.m_PathID, sf),
            new PPtr<Component>(0, lodGroupA.m_PathID, sf)
        };

        // Group B: enabled with EMPTY LOD0 (0 renderers on LOD0, geometry on LOD1).
        var groupBGo = CreateSyntheticObject<GameObject>(sf, nextId++, ClassIDType.GameObject);
        groupBGo.m_Name = "Ceiling_EmptyLod0";
        groupBGo.m_IsActive = true;
        var groupBTr = CreateSyntheticObject<Transform>(sf, nextId++, ClassIDType.Transform);
        groupBTr.m_GameObject = new PPtr<GameObject>(0, groupBGo.m_PathID, sf);
        groupBTr.m_LocalPosition = new Vector3(10f, 0f, 0f);
        groupBTr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        groupBTr.m_LocalScale = new Vector3(1f, 1f, 1f);
        groupBTr.m_Father = new PPtr<Transform>(0, 0, sf);

        var (ceilGo, ceilTr, ceilMr) = CreateRendererNode(sf, ref nextId, "Ceiling_LOD1Only", mesh, groupBTr);
        groupBTr.m_Children = new[] { new PPtr<Transform>(0, ceilTr.m_PathID, sf) };

        var lodGroupB = CreateSyntheticObject<LODGroup>(sf, nextId++, ClassIDType.LODGroup);
        lodGroupB.m_GameObject = new PPtr<GameObject>(0, groupBGo.m_PathID, sf);
        lodGroupB.m_LocalReferencePoint = Vector3.Zero;
        lodGroupB.m_Size = 10f;
        lodGroupB.m_Enabled = true;
        lodGroupB.m_LODs = new[]
        {
            new LOD { screenRelativeHeight = 0.60f, renderers = Array.Empty<PPtr<Renderer>>() },
            new LOD { screenRelativeHeight = 0.05f, renderers = new[] { new PPtr<Renderer>(0, ceilMr.m_PathID, sf) } }
        };
        groupBGo.m_Transform = groupBTr;
        groupBGo.m_Components = new[]
        {
            new PPtr<Component>(0, groupBTr.m_PathID, sf),
            new PPtr<Component>(0, lodGroupB.m_PathID, sf)
        };

        // Group C: disabled LODGroup (m_Enabled = false -> Unity draws ALL tiers).
        var groupCGo = CreateSyntheticObject<GameObject>(sf, nextId++, ClassIDType.GameObject);
        groupCGo.m_Name = "Disabled_GroupC";
        groupCGo.m_IsActive = true;
        var groupCTr = CreateSyntheticObject<Transform>(sf, nextId++, ClassIDType.Transform);
        groupCTr.m_GameObject = new PPtr<GameObject>(0, groupCGo.m_PathID, sf);
        groupCTr.m_LocalPosition = new Vector3(10f, 0f, 0f);
        groupCTr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        groupCTr.m_LocalScale = new Vector3(1f, 1f, 1f);
        groupCTr.m_Father = new PPtr<Transform>(0, 0, sf);

        var (dis0Go, dis0Tr, dis0Mr) = CreateRendererNode(sf, ref nextId, "Disabled_LOD0", mesh, groupCTr);
        var (dis1Go, dis1Tr, dis1Mr) = CreateRendererNode(sf, ref nextId, "Disabled_LOD1", mesh, groupCTr);
        groupCTr.m_Children = new[]
        {
            new PPtr<Transform>(0, dis0Tr.m_PathID, sf),
            new PPtr<Transform>(0, dis1Tr.m_PathID, sf)
        };

        var lodGroupC = CreateSyntheticObject<LODGroup>(sf, nextId++, ClassIDType.LODGroup);
        lodGroupC.m_GameObject = new PPtr<GameObject>(0, groupCGo.m_PathID, sf);
        lodGroupC.m_LocalReferencePoint = Vector3.Zero;
        lodGroupC.m_Size = 1f;
        lodGroupC.m_Enabled = false;
        lodGroupC.m_LODs = new[]
        {
            new LOD { screenRelativeHeight = 0.80f, renderers = new[] { new PPtr<Renderer>(0, dis0Mr.m_PathID, sf) } },
            new LOD { screenRelativeHeight = 0.20f, renderers = new[] { new PPtr<Renderer>(0, dis1Mr.m_PathID, sf) } }
        };
        groupCGo.m_Transform = groupCTr;
        groupCGo.m_Components = new[]
        {
            new PPtr<Component>(0, groupCTr.m_PathID, sf),
            new PPtr<Component>(0, lodGroupC.m_PathID, sf)
        };

        // Standalone non-LOD renderer
        var (standaloneGo, _, _) = CreateRendererNode(sf, ref nextId, "Standalone_Mesh", mesh, localPos: new Vector3(10f, 0f, 0f));

        var roots = new[] { groupAGo, groupBGo, groupCGo, standaloneGo };
        var snapshot = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "SyntheticLodScene");

        // Preview snapshot retains ALL renderers across all LOD tiers (never deletes LOD1/LOD2 at load time).
        Assert.Equal(0, snapshot.SkippedLodRendererCount);
        Assert.Equal(8, snapshot.Items.Count);
        Assert.NotNull(snapshot.LodGroups);
        Assert.Equal(3, snapshot.LodGroups!.Count);

        var infoA = snapshot.LodGroups[0];
        Assert.Equal(-12f, infoA.WorldReferencePoint.X, precision: 3);
        Assert.Equal(0f, infoA.WorldReferencePoint.Y, precision: 3);
        Assert.Equal(0f, infoA.WorldReferencePoint.Z, precision: 3);
        Assert.Equal(10f, infoA.WorldSize, precision: 3);
        Assert.True(infoA.Enabled);
        Assert.Equal(1, infoA.FadeMode);
        Assert.Equal(new[] { 0.60f, 0.25f, 0.05f }, infoA.ScreenRelativeTransitionHeights);

        var sharedItem = snapshot.Items.Single(i => i.Name == "Prop_Shared01");
        Assert.Equal(0, sharedItem.LodGroupIndex);
        Assert.Equal(0b11u, sharedItem.LodMask);

        var ceilItem = snapshot.Items.Single(i => i.Name == "Ceiling_LOD1Only");
        Assert.Equal(1, ceilItem.LodGroupIndex);
        Assert.Equal(0b10u, ceilItem.LodMask);

        var standaloneItem = snapshot.Items.Single(i => i.Name == "Standalone_Mesh");
        Assert.Equal(-1, standaloneItem.LodGroupIndex);
        Assert.Equal(0u, standaloneItem.LodMask);

        // Verify Scene3DCullingAccelerator perspective switching:
        // fovY = 60 deg -> 2 * tan(30 deg) = 1.1547005; WorldSize = 10
        // dist = 10 -> relHeight = 0.866 -> LOD0
        // dist = 25 -> relHeight = 0.346 -> LOD1
        // dist = 80 -> relHeight = 0.108 -> LOD2
        // dist = 250 -> relHeight = 0.035 -> Culled (0)
        var acc = Scene3DCullingAccelerator.GetOrCreate(snapshot);
        Assert.Equal(3, acc.LodGroupCount);
        float fovYRad = 60f * (MathF.PI / 180f);
        uint[] masks = new uint[3];
        var filtersNoFrustum = new Scene3DFilterOptions(
            ShowRenderers: true, ShowColliders: false, ShowTriggers: false,
            ShowInactiveObjects: false, EnableFrustumCulling: false, VisibleLayers: null,
            EnableOcclusionCulling: false, EnableLodGroups: true);

        HashSet<string> VisibleNamesAt(NVector3 camPos, bool enableLodGroups, bool isOrtho = false, float orthoSize = 1f)
        {
            acc.EvaluateActiveLodMasks(camPos, fovYRad, isOrtho, orthoSize, enableLodGroups, lodBias: 1f, masks);
            var outIdx = new List<int>();
            acc.CullFrustum(default, filtersNoFrustum, outIdx, out _, out _, activeLodMasks: masks);
            return outIdx.Select(i => snapshot.Items[i].Name).ToHashSet(StringComparer.Ordinal);
        }

        // Close (dist = 10 from (-12,0,0)): Group A -> LOD0 + Shared; Group B -> empty LOD0 (hidden); Group C disabled -> both; Standalone -> visible.
        var nearVisible = VisibleNamesAt(new NVector3(-12f, 0f, 10f), enableLodGroups: true);
        Assert.Contains("Prop_LOD0", nearVisible);
        Assert.Contains("Prop_Shared01", nearVisible);
        Assert.DoesNotContain("Prop_LOD1", nearVisible);
        Assert.DoesNotContain("Prop_LOD2", nearVisible);
        Assert.DoesNotContain("Ceiling_LOD1Only", nearVisible);
        Assert.Contains("Disabled_LOD0", nearVisible);
        Assert.Contains("Disabled_LOD1", nearVisible);
        Assert.Contains("Standalone_Mesh", nearVisible);

        // Medium (dist = 25): Group A -> LOD1 + Shared; Group B -> LOD1 (Ceiling visible!).
        var medVisible = VisibleNamesAt(new NVector3(-12f, 0f, 25f), enableLodGroups: true);
        Assert.DoesNotContain("Prop_LOD0", medVisible);
        Assert.Contains("Prop_LOD1", medVisible);
        Assert.Contains("Prop_Shared01", medVisible);
        Assert.DoesNotContain("Prop_LOD2", medVisible);
        Assert.Contains("Ceiling_LOD1Only", medVisible);
        Assert.Contains("Disabled_LOD0", medVisible);
        Assert.Contains("Disabled_LOD1", medVisible);

        // Far (dist = 80): Group A -> LOD2 only (Shared hidden!).
        var farVisible = VisibleNamesAt(new NVector3(-12f, 0f, 80f), enableLodGroups: true);
        Assert.DoesNotContain("Prop_LOD0", farVisible);
        Assert.DoesNotContain("Prop_LOD1", farVisible);
        Assert.DoesNotContain("Prop_Shared01", farVisible);
        Assert.Contains("Prop_LOD2", farVisible);
        Assert.Contains("Ceiling_LOD1Only", farVisible);

        // Very far (dist = 250): Group A culled, Group B culled, Group C (disabled) & Standalone remain visible!
        var culledVisible = VisibleNamesAt(new NVector3(-12f, 0f, 250f), enableLodGroups: true);
        Assert.DoesNotContain("Prop_LOD0", culledVisible);
        Assert.DoesNotContain("Prop_LOD1", culledVisible);
        Assert.DoesNotContain("Prop_LOD2", culledVisible);
        Assert.DoesNotContain("Prop_Shared01", culledVisible);
        Assert.DoesNotContain("Ceiling_LOD1Only", culledVisible);
        Assert.Contains("Disabled_LOD0", culledVisible);
        Assert.Contains("Disabled_LOD1", culledVisible);
        Assert.Contains("Standalone_Mesh", culledVisible);

        // Orthographic switching + ExtractLodProjectionParameters verification
        var orthoProjMed = Scene3DCameraInfo.OrthographicProjection(aspect: 16f / 9f, size: 15f, near: 0.1f, far: 100f);
        Scene3DCullingAccelerator.ExtractLodProjectionParameters(in orthoProjMed, out _, out bool extractedOrtho, out float extractedOrthoSize);
        Assert.True(extractedOrtho);
        Assert.Equal(15f, extractedOrthoSize, precision: 3);
        // relHeight = 10 / (2 * 15) = 0.333 -> LOD1
        var orthoMedVisible = VisibleNamesAt(NVector3.Zero, enableLodGroups: true, isOrtho: true, orthoSize: extractedOrthoSize);
        Assert.Contains("Prop_LOD1", orthoMedVisible);
        Assert.Contains("Prop_Shared01", orthoMedVisible);
        Assert.DoesNotContain("Prop_LOD0", orthoMedVisible);
        Assert.Contains("Ceiling_LOD1Only", orthoMedVisible);

        // EnableLodGroups = false: picks FirstNonEmptyTierMask (Group A -> LOD0 only, zero z-fighting; Group B -> LOD1 visible!; Group C disabled -> all!).
        var lodOffVisible = VisibleNamesAt(new NVector3(-12f, 0f, 250f), enableLodGroups: false);
        Assert.Contains("Prop_LOD0", lodOffVisible);
        Assert.Contains("Prop_Shared01", lodOffVisible);
        Assert.DoesNotContain("Prop_LOD1", lodOffVisible);
        Assert.DoesNotContain("Prop_LOD2", lodOffVisible);
        Assert.Contains("Ceiling_LOD1Only", lodOffVisible);
        Assert.Contains("Disabled_LOD0", lodOffVisible);
        Assert.Contains("Disabled_LOD1", lodOffVisible);
        Assert.Contains("Standalone_Mesh", lodOffVisible);

        // Verify LBVH QueryFrustum, QueryOrthoBox, and QuerySphere all enforce activeLodMasks identically.
        var lookCamPos = new NVector3(-12f, 0f, 25f);
        var view = NMatrix.CreateLookAt(lookCamPos, new NVector3(-12f, 0f, 0f), NVector3.UnitY);
        var proj = new FreeFlyCameraState { FovDegrees = 60f }.ComputeProjectionMatrix(16f / 9f);
        var frustum = ViewFrustum.FromViewProjection(view * proj);
        acc.EvaluateActiveLodMasks(lookCamPos, fovYRad, isOrtho: false, orthoSize: 1f, enableLodGroups: true, lodBias: 1f, masks);
        var lbvhOut = new List<int>();
        acc.QueryFrustum(in frustum, lbvhOut, activeLodMasks: masks);
        var lbvhNames = lbvhOut.Select(i => snapshot.Items[i].Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Prop_LOD1", lbvhNames);
        Assert.Contains("Prop_Shared01", lbvhNames);
        Assert.DoesNotContain("Prop_LOD0", lbvhNames);
        Assert.DoesNotContain("Prop_LOD2", lbvhNames);

        var orthoShadowOut = new List<int>();
        acc.QueryOrthoBox(NVector3.UnitX, NVector3.UnitY, NVector3.UnitZ, -50f, 50f, -50f, 50f, -50f, 50f, orthoShadowOut, out _, activeLodMasks: masks);
        var orthoShadowNames = orthoShadowOut.Select(i => snapshot.Items[i].Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Prop_LOD1", orthoShadowNames);
        Assert.Contains("Prop_Shared01", orthoShadowNames);
        Assert.DoesNotContain("Prop_LOD0", orthoShadowNames);
        Assert.DoesNotContain("Prop_LOD2", orthoShadowNames);

        var sphereShadowOut = new List<int>();
        acc.QuerySphere(new NVector3(-10f, 0f, 0f), 20f, sphereShadowOut, activeLodMasks: masks);
        var sphereShadowNames = sphereShadowOut.Select(i => snapshot.Items[i].Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Prop_LOD1", sphereShadowNames);
        Assert.Contains("Prop_Shared01", sphereShadowNames);
        Assert.DoesNotContain("Prop_LOD0", sphereShadowNames);
        Assert.DoesNotContain("Prop_LOD2", sphereShadowNames);

        // Export safety assertion: ModelConverter.ComputeLodGroupExclusions stays 100% untouched!
        var exportExclusions = ModelConverter.ComputeLodGroupExclusions(roots, targetLodLevel: 0, includeInactive: true);
        Assert.False(exportExclusions.IsExcluded(lod0Mr));
        Assert.False(exportExclusions.IsExcluded(sharedMr));
        Assert.True(exportExclusions.IsExcluded(lod1Mr));
        Assert.True(exportExclusions.IsExcluded(lod2Mr));
        Assert.False(exportExclusions.IsExcluded(dis0Mr));
        Assert.False(exportExclusions.IsExcluded(dis1Mr));
    }

    [Fact]
    public void CaptureScene3DShaderViewRequest_FiltersShadowCastersByActiveLod_TogglesGpuOcclusion_AndCleansSwapState()
    {
        var lodGroups = new[]
        {
            // Group 0 in front of camera at (0,0,0), WorldSize = 10, thresholds [0.60, 0.25, 0.05]
            new Scene3DLodGroupInfo(new NVector3(0f, 0f, 0f), 10f, new[] { 0.60f, 0.25f, 0.05f }, Enabled: true, FadeMode: 0),
            // Group 1 behind camera at (0,0,40), WorldSize = 10, thresholds [0.60, 0.25, 0.05]
            new Scene3DLodGroupInfo(new NVector3(0f, 0f, 40f), 10f, new[] { 0.60f, 0.25f, 0.05f }, Enabled: true, FadeMode: 0)
        };

        var items = new[]
        {
            CreateRenderItem(0, "Front_LOD0", new NVector3(0f, 0f, 0f), lodGroupIndex: 0, lodMask: 0b001u),
            CreateRenderItem(1, "Front_LOD1", new NVector3(0f, 0f, 0f), lodGroupIndex: 0, lodMask: 0b010u),
            CreateRenderItem(2, "Front_LOD2", new NVector3(0f, 0f, 0f), lodGroupIndex: 0, lodMask: 0b100u),
            CreateRenderItem(3, "Behind_LOD0", new NVector3(0f, 0f, 40f), lodGroupIndex: 1, lodMask: 0b001u),
            CreateRenderItem(4, "Behind_LOD1", new NVector3(0f, 0f, 40f), lodGroupIndex: 1, lodMask: 0b010u),
            CreateRenderItem(5, "Standalone_ShadowsOnly", new NVector3(0f, 0f, 35f), lodGroupIndex: -1, lodMask: 0u, castShadows: Renderer.ShadowCastingModeShadowsOnly)
        };

        var meshA = new Scene3DUniqueMesh
        {
            MeshIndex = 0,
            Name = "MeshA",
            PreparedGeometry = new Scene3DMeshGeometryPayload
            {
                InterleavedPosNormUv = new float[24],
                Indices = new[] { 0, 1, 2 }
            },
            LocalMin = new NVector3(-1f),
            LocalMax = new NVector3(1f)
        };

        var snapshotA = new Scene3DPreviewSnapshot
        {
            SceneTitle = "LodShadowScene",
            UniqueMeshes = new[] { meshA },
            Items = items,
            LodGroups = lodGroups,
            BoundsMin = new NVector3(-50f),
            BoundsMax = new NVector3(50f),
            FocusBoundsMin = new NVector3(-10f),
            FocusBoundsMax = new NVector3(10f),
            RendererItemCount = items.Length
        };

        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: () => true);
        Assert.True(vm.EnableLodGroups);
        Assert.True(vm.CreateFilterOptions().EnableLodGroups);

        var control = new MeshPreviewControl
        {
            Width = 1280,
            Height = 720
        };
        control.Measure(new global::Avalonia.Size(1280, 720));
        control.Arrange(new global::Avalonia.Rect(0, 0, 1280, 720));
        vm.LoadSnapshot(snapshotA);
        control.LoadFullScene3DStreaming(snapshotA, vm);
        vm.EnableFrustumCulling = true;
        vm.EnableShadows = true;
        vm.EnableOcclusionCulling = true;

        // Place camera at (0,0,10) looking toward (0,0,0):
        // - Front group (at 0,0,0): dist = 10 -> relHeight = 0.866 -> LOD0
        // - Behind group (at 0,0,40): dist = 30 -> relHeight = 0.289 -> LOD1 (off-screen shadow caster!)
        var eye = new NVector3(0f, 0f, 10f);
        var view = NMatrix.CreateLookAt(eye, NVector3.Zero, NVector3.UnitY);
        var proj = new FreeFlyCameraState { FovDegrees = 60f }.ComputeProjectionMatrix(1280f / 720f);
        _ = control.TrySelectScene3DShaderFrameForComposite(view, proj, eye);

        var req = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(req);
        Assert.True(req!.EnableGpuOcclusionCulling);

        var capturedNames = req.Items.Select(x => x.Item.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Front_LOD0", capturedNames);
        Assert.DoesNotContain("Front_LOD1", capturedNames);
        Assert.DoesNotContain("Front_LOD2", capturedNames);
        Assert.DoesNotContain("Behind_LOD0", capturedNames);
        Assert.Contains("Behind_LOD1", capturedNames);
        Assert.Contains(req.Items, x => x.Item.Name == "Behind_LOD1" && x.IsShadowOnlyCapture);
        Assert.Contains("Standalone_ShadowsOnly", capturedNames);

        // Unchecking LOD toggle bumps dirty version and forces first non-empty tier (LOD0) for both front and off-screen shadow casters.
        long dirtyBefore = control.SceneShaderDirtyVersion;
        vm.EnableLodGroups = false;
        Assert.True(control.SceneShaderDirtyVersion > dirtyBefore);
        var lodOffReq = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(lodOffReq);
        var lodOffNames = lodOffReq!.Items.Select(x => x.Item.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Front_LOD0", lodOffNames);
        Assert.Contains("Behind_LOD0", lodOffNames);
        Assert.DoesNotContain("Behind_LOD1", lodOffNames);

        // Unchecking Occlusion Cull propagates EnableGpuOcclusionCulling = false.
        vm.EnableOcclusionCulling = false;
        var occOffReq = control.CaptureScene3DShaderViewRequest();
        Assert.NotNull(occOffReq);
        Assert.False(occOffReq!.EnableGpuOcclusionCulling);

        // Verify CPU Scene3DOcclusionCuller bypass invariant: bypassed in D3D11 unified shader view, active in legacy OpenGL / diagnostic modes.
        Assert.False(MeshPreviewControl.ShouldRunCpuOcclusionCulling(isUnifiedSingle: false, isShaderViewEnabled: true, Scene3DDisplayMode.LitPbr, enableOcclusionCulling: true));
        Assert.True(MeshPreviewControl.ShouldRunCpuOcclusionCulling(isUnifiedSingle: false, isShaderViewEnabled: false, Scene3DDisplayMode.LitPbr, enableOcclusionCulling: true));
        Assert.True(MeshPreviewControl.ShouldRunCpuOcclusionCulling(isUnifiedSingle: false, isShaderViewEnabled: true, Scene3DDisplayMode.Wireframe, enableOcclusionCulling: true));
        Assert.False(MeshPreviewControl.ShouldRunCpuOcclusionCulling(isUnifiedSingle: false, isShaderViewEnabled: false, Scene3DDisplayMode.LitPbr, enableOcclusionCulling: false));

        // Verify ViewModel telemetry LOD and GPU occlusion badge formatting.
        vm.UpdateTelemetry(10, 5, 2, 1);
        Assert.Equal(0, vm.CulledByLodCount);
        Assert.False(vm.IsGpuOcclusionActive);
        Assert.Contains("Occluded: 1", vm.StatsSummaryText, StringComparison.Ordinal);
        Assert.DoesNotContain("LOD:", vm.StatsSummaryText, StringComparison.Ordinal);
        Assert.DoesNotContain("LOD1+:", vm.StatsSummaryText, StringComparison.Ordinal);

        vm.UpdateTelemetry(10, 5, 2, 1, 350);
        Assert.Equal(350, vm.CulledByLodCount);
        Assert.Contains("| LOD1+: 350", vm.StatsSummaryText, StringComparison.Ordinal);

        vm.EnableLodGroups = true;
        Assert.Contains("| LOD: 350", vm.StatsSummaryText, StringComparison.Ordinal);

        vm.UpdateTelemetry(10, 5, 2, 0, 350, isGpuOcclusionActive: true);
        Assert.True(vm.IsGpuOcclusionActive);
        Assert.Contains("Occluded: GPU", vm.StatsSummaryText, StringComparison.Ordinal);
        Assert.Contains("| LOD: 350", vm.StatsSummaryText, StringComparison.Ordinal);

        vm.EnableLodGroups = false;
        Assert.Contains("Occluded: GPU", vm.StatsSummaryText, StringComparison.Ordinal);
        Assert.Contains("| LOD1+: 350", vm.StatsSummaryText, StringComparison.Ordinal);

        vm.UpdateTelemetry(10, 5, 2, 0, 0, isGpuOcclusionActive: false);
        Assert.False(vm.IsGpuOcclusionActive);
        Assert.Contains("Occluded: 0", vm.StatsSummaryText, StringComparison.Ordinal);
        Assert.DoesNotContain("LOD", vm.StatsSummaryText, StringComparison.Ordinal);

        // Verify clean scene-swap memory release in LoadFullScene3DStreaming.
        var uploadedFrame = new Scene3DShaderFrame(4, 4, new byte[64], new float[16], new HashSet<int> { 0 }, IsUnifiedSceneFrame: true);
        SetPrivateField(control, "uploadedScene3DShaderFrame", uploadedFrame);
        var planner = Assert.IsType<SceneDrawPlanner>(GetPrivateField(control, "_drawPlan"));
        var opaqueBuckets = Assert.IsType<Dictionary<SceneBatchKey, List<Scene3DRenderItem>>>(
            GetPrivateField(planner, "_cullable"));
        opaqueBuckets.Add(default, new List<Scene3DRenderItem> { items[0] });
        Assert.Single(opaqueBuckets);

        var snapshotB = new Scene3DPreviewSnapshot
        {
            SceneTitle = "SceneB",
            UniqueMeshes = Array.Empty<Scene3DUniqueMesh>(),
            Items = Array.Empty<Scene3DRenderItem>(),
            BoundsMin = new NVector3(-1f),
            BoundsMax = new NVector3(1f),
            FocusBoundsMin = new NVector3(-1f),
            FocusBoundsMax = new NVector3(1f)
        };
        control.LoadFullScene3DStreaming(snapshotB, vm);

        Assert.Null(meshA.PreparedGeometry);
        Assert.Null(GetPrivateField(control, "uploadedScene3DShaderFrame"));
        Assert.Empty(opaqueBuckets);
    }

    [Fact]
    public void SqliteScene3DLayoutCacheV30_RoundTripsLodGroups_AndPrunesObsoleteVersionRowsByPrefix()
    {
        int currentVersion = SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion;
        Assert.True(currentVersion >= 30);

        string tempRoot = Path.Combine(Path.GetTempPath(), "AssetStudio_LodV30_" + Guid.NewGuid().ToString("N"));
        string cacheDir = Path.Combine(tempRoot, "cache");
        string projectDir = Path.Combine(tempRoot, "project");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "level0"), new byte[64]);
        try
        {
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            string signature = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "2022.3.40f1", new List<AssetHandle>(), preserveSemanticRelations: false));
            string dbPath = cache.GetDbPath(projectDir);

            long projectId;
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
            {
                conn.Open();
                using var sel = conn.CreateCommand();
                sel.CommandText = "SELECT Id FROM Projects LIMIT 1;";
                projectId = Convert.ToInt64(sel.ExecuteScalar());

                // Seed obsolete rows sharing prefix + one current-version sibling build + one unrelated scene with underscore.
                void SeedRow(string key, int formatVersion)
                {
                    using var seed = conn.CreateCommand();
                    seed.CommandText = @"
                        INSERT INTO Scene3DLayoutCache (
                            ProjectId, SceneKey, RendererCount, ColliderCount, UniqueMeshCount,
                            FormatVersion, UncompressedBytes, PayloadBlob, UpdatedUtc)
                        VALUES (@pid, @key, 1, 0, 1, @ver, 4, X'01020304', '2026-01-01T00:00:00Z');";
                    seed.Parameters.AddWithValue("@pid", projectId);
                    seed.Parameters.AddWithValue("@key", key);
                    seed.Parameters.AddWithValue("@ver", formatVersion);
                    seed.ExecuteNonQuery();
                }

                SeedRow("path:Assets/Scenes/Zone_A.unity", 22);
                SeedRow("path:Assets/Scenes/Zone_A.unity|orig:1111111111111111", 29);
                SeedRow("path:Assets/Scenes/Zone_A.unity|orig:2222222222222222", currentVersion);
                SeedRow("path:Assets/Scenes/Zone_A.unity_Extra", 22);
            }

            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "Zone_A",
                UniqueMeshes = new[]
                {
                    new Scene3DUniqueMesh
                    {
                        MeshIndex = 0,
                        Name = "SM_Arch",
                        MeshSourceFileName = "sharedassets0.assets",
                        MeshPathId = 9001,
                        LocalMin = new NVector3(-1f),
                        LocalMax = new NVector3(1f)
                    }
                },
                Items = new[]
                {
                    CreateRenderItem(0, "Arch_LOD0", NVector3.Zero, lodGroupIndex: 0, lodMask: 0b01u),
                    CreateRenderItem(1, "Arch_Shared", NVector3.Zero, lodGroupIndex: 0, lodMask: 0b11u),
                    CreateRenderItem(2, "Arch_CeilingL1", NVector3.Zero, lodGroupIndex: 1, lodMask: 0b10u),
                    CreateRenderItem(3, "Arch_NonLod", NVector3.Zero, lodGroupIndex: -1, lodMask: 0u)
                },
                LodGroups = new[]
                {
                    new Scene3DLodGroupInfo(new NVector3(-4.5f, 2f, 8.25f), 14.5f, new[] { 0.65f, 0.20f, 0.04f }, Enabled: true, FadeMode: 2),
                    new Scene3DLodGroupInfo(new NVector3(1f, 3f, -2f), 6.0f, new[] { 0.10f, 0.01f }, Enabled: false, FadeMode: 0)
                },
                BoundsMin = new NVector3(-10f),
                BoundsMax = new NVector3(10f),
                FocusBoundsMin = new NVector3(-5f),
                FocusBoundsMax = new NVector3(5f),
                RendererItemCount = 4
            };

            string currentKey = "path:Assets/Scenes/Zone_A.unity|orig:3333333333333333";
            Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, currentKey, snapshot));

            // Round-trip verification through TryLoadCachedScene3DLayout + BuildMetadataSnapshotFromCachedLayout.
            Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, currentKey, out var loadedLayout));
            Assert.NotNull(loadedLayout);
            Assert.Equal(2, loadedLayout!.LodGroups.Count);
            Assert.Equal(new NVector3(-4.5f, 2f, 8.25f), loadedLayout.LodGroups[0].WorldReferencePoint);
            Assert.Equal(14.5f, loadedLayout.LodGroups[0].WorldSize);
            Assert.Equal(new[] { 0.65f, 0.20f, 0.04f }, loadedLayout.LodGroups[0].ScreenRelativeTransitionHeights);
            Assert.True(loadedLayout.LodGroups[0].Enabled);
            Assert.Equal(2, loadedLayout.LodGroups[0].FadeMode);
            Assert.False(loadedLayout.LodGroups[1].Enabled);

            var rehydrated = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(loadedLayout);
            Assert.NotNull(rehydrated.LodGroups);
            Assert.Equal(2, rehydrated.LodGroups!.Count);
            Assert.Equal(0, rehydrated.Items[0].LodGroupIndex);
            Assert.Equal(0b01u, rehydrated.Items[0].LodMask);
            Assert.Equal(0, rehydrated.Items[1].LodGroupIndex);
            Assert.Equal(0b11u, rehydrated.Items[1].LodMask);
            Assert.Equal(1, rehydrated.Items[2].LodGroupIndex);
            Assert.Equal(0b10u, rehydrated.Items[2].LodMask);
            Assert.Equal(-1, rehydrated.Items[3].LodGroupIndex);
            Assert.Equal(0u, rehydrated.Items[3].LodMask);

            // Verify zero-LODGroup fast-path round-trip too.
            var noLodSnapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "NoLodScene",
                UniqueMeshes = snapshot.UniqueMeshes,
                Items = new[] { CreateRenderItem(0, "Plain", NVector3.Zero, lodGroupIndex: -1, lodMask: 0u) },
                LodGroups = null,
                BoundsMin = new NVector3(-1f),
                BoundsMax = new NVector3(1f),
                FocusBoundsMin = new NVector3(-1f),
                FocusBoundsMax = new NVector3(1f),
                RendererItemCount = 1
            };
            string noLodKey = "path:Assets/Scenes/Plain.unity|orig:4444444444444444";
            Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, noLodKey, noLodSnapshot));
            Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, noLodKey, out var loadedNoLod));
            Assert.NotNull(loadedNoLod);
            Assert.Empty(loadedNoLod!.LodGroups);
            Assert.Equal(-1, loadedNoLod.Items[0].LodGroupIndex);
            Assert.Equal(0u, loadedNoLod.Items[0].LodMask);

            // Verify obsolete rows for the same SceneKey prefix were pruned while current v30 siblings & unrelated scenes stayed intact!
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
            {
                conn.Open();
                using var q = conn.CreateCommand();
                q.CommandText = "SELECT SceneKey, FormatVersion FROM Scene3DLayoutCache WHERE ProjectId = @pid ORDER BY SceneKey;";
                q.Parameters.AddWithValue("@pid", projectId);
                var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
                using var r = q.ExecuteReader();
                while (r.Read())
                {
                    remaining[r.GetString(0)] = r.GetInt32(1);
                }

                Assert.False(remaining.ContainsKey("path:Assets/Scenes/Zone_A.unity"));
                Assert.False(remaining.ContainsKey("path:Assets/Scenes/Zone_A.unity|orig:1111111111111111"));
                Assert.Equal(currentVersion, remaining["path:Assets/Scenes/Zone_A.unity|orig:2222222222222222"]);
                Assert.Equal(currentVersion, remaining[currentKey]);
                Assert.Equal(22, remaining["path:Assets/Scenes/Zone_A.unity_Extra"]);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static Scene3DRenderItem CreateRenderItem(
        int index,
        string name,
        NVector3 center,
        int lodGroupIndex,
        uint lodMask,
        byte castShadows = Renderer.ShadowCastingModeOn)
    {
        return new Scene3DRenderItem
        {
            Index = index,
            MeshIndex = 0,
            Name = name,
            HierarchyPath = name,
            Layer = 0,
            IsActive = true,
            WorldMatrix = NMatrix.CreateTranslation(center),
            WorldMin = center - new NVector3(0.5f),
            WorldMax = center + new NVector3(0.5f),
            CastShadows = castShadows,
            LodGroupIndex = lodGroupIndex,
            LodMask = lodMask,
            GameObjectPathId = 1000 + index,
            SourceFileName = "scene0.assets"
        };
    }

    private static object? GetPrivateField(object target, string name)
    {
        var field = target.GetType().GetField(name, PrivateInstance);
        Assert.NotNull(field);
        return field!.GetValue(target);
    }

    private static void SetPrivateField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, PrivateInstance);
        Assert.NotNull(field);
        field!.SetValue(target, value);
    }
}
