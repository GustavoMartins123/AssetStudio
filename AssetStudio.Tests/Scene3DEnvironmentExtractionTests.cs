#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;

namespace AssetStudio.Tests;

public sealed class Scene3DEnvironmentExtractionTests
{
    [Theory]
    [InlineData(2020, 69L, 69L)]
    [InlineData(2020, 0L, 74L)]
    [InlineData(2021, 69L, 69L)]
    [InlineData(2021, 0L, 74L)]
    public void PlayerPipeline_UsesTheSelectedQualityLevel(int year, long overrideId, long expected)
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "globalgamemanagers", [year, 3, 25, 1]);
        using var bytes = new MemoryStream();
        using var w = new BinaryWriter(bytes, Encoding.UTF8, true);
        w.Write(1); // selected level
        w.Write(2);
        WriteLevel("Low", 48L);
        WriteLevel("Highest", overrideId);
        w.Write(0); // per-platform defaults
        long graphicsStart = bytes.Position;
        w.Write(new byte[8 * 16 + 4]); // built-in shaders and video shader mode
        w.Write(2);
        WritePPtr(w, 1, 8);
        WritePPtr(w, 1, 9);
        w.Write(1);
        WritePPtr(w, 1, 10);
        if (year == 2021) w.Write(19); // preload time limit
        WritePPtr(w, 1, 11); // sprite material
        WritePPtr(w, 1, 74);
        file.reader = new FileReader(file.fileName, new MemoryStream(bytes.ToArray())) { Endian = EndianType.LittleEndian };
        file.m_Objects.Add(Info(ClassIDType.QualitySettings, year == 2020 ? "6AF9DB8F2E101CAC5AD39A8981D8FBC6" : "8241E914E4354F2B3A08F23C4E6B7C9B", 0, graphicsStart));
        file.m_Objects.Add(Info(ClassIDType.GraphicsSettings, year == 2020 ? "C6012F70E1F99F05270B166223CC9230" : "9B60E765E21D199E3EAEF5540018E8DA", graphicsStart, bytes.Length));

        var pipeline = PlayerRenderPipelineSettings.ReadActivePipeline(file, manager.TypeTreeStore);
        Assert.NotNull(pipeline);
        Assert.Equal(1, pipeline.m_FileID);
        Assert.Equal(expected, pipeline.m_PathID);

        void WriteLevel(string name, long id)
        {
            WriteAlignedString(w, name);
            w.Write(new byte[year == 2020 ? 120 : 124]); // aligned fixed fields preceding customRenderPipeline
            WritePPtr(w, 1, id);
        }

        static ObjectInfo Info(ClassIDType kind, string hash, long start, long end) => new()
        {
            classID = (int)kind, byteStart = start, byteSize = (uint)(end - start),
            serializedType = new() { classID = (int)kind, m_OldTypeHash = Convert.FromHexString(hash) }
        };
    }

    [Fact]
    public void ViewProjectionAndCameraRendererCanChangeIndependently()
    {
        var camera = new Scene3DCameraInfo(new("level", 7, "level#7"), "Main", new(2, 3, -8),
            System.Numerics.Vector3.UnitZ, System.Numerics.Vector3.UnitY, 0.2f, 150, 60, 4,
            uint.MaxValue, true, true, false, null, null) { Renderer = "2D Renderer" };
        var snapshot = new Scene3DPreviewSnapshot
        {
            Environment = new() { DefaultRenderer = "Universal Renderer", Cameras = [camera] }
        };
        var bytes = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var cached = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(bytes, "level")!);
        var vm = new Scene3DPreviewViewModel(() => true);
        vm.LoadSnapshot(cached);
        Assert.Equal(Scene3DCameraChoice.Studio, vm.SelectedCamera);
        Assert.True(vm.IsStudioCamera);
        vm.SelectedCamera = vm.CameraChoices.Single(choice => choice.Camera == camera);
        Assert.Equal(camera, vm.SelectedCamera.Camera);
        Assert.Contains("Orthographic", vm.SelectedCamera.Label);
        Assert.Contains("2D Renderer", vm.CameraRendererOverrideText);
        Assert.True(vm.Uses2DRenderer);
        Assert.False(vm.UsesPlanarNavigation);
        Assert.Equal(1f, camera.Projection(2, vm.ForcePerspective).M44);
        vm.SelectedViewModeIndex = 2;
        Assert.Equal(0f, camera.Projection(2, vm.ForcePerspective).M44);
        Assert.True(vm.Uses2DRenderer);
        vm.SelectedViewModeIndex = 1;
        vm.SelectedCamera = Scene3DCameraChoice.Studio;
        Assert.Empty(vm.CameraRendererOverrideText);
        Assert.False(vm.Uses2DRenderer);
        Assert.True(vm.UsesPlanarNavigation);
        Assert.False(vm.CanUseFreeCamera);

        var planar = new ScenePlanarCamera();
        var min = new System.Numerics.Vector3(-3, -2, 0);
        var max = new System.Numerics.Vector3(3, 2, 2);
        planar.Frame(min, max, min, max, 2f, camera);
        var before = planar.Eye;
        planar.Pan(-10, 5, 100);
        Assert.Equal(before.X + 0.8f, planar.Eye.X, 4);
        Assert.Equal(before.Y - 0.4f, planar.Eye.Y, 4);
        Assert.Equal(before.Z, planar.Eye.Z);
        var projection = planar.Projection(2);
        planar.Zoom(1);
        Assert.True(planar.Projection(2).M22 > projection.M22);
        Assert.Equal(1f, projection.M44);
        vm.SelectedViewModeIndex = 0;
        Assert.True(vm.CanUseFreeCamera);
    }

    [Fact]
    public void Renderer2D_SelectsItsColorPassWhenTheShaderAlsoHasAForwardPass()
    {
        var forward = new ShaderPreviewPassDefinition(PassType.Normal, "Forward", "UniversalForward", "", [0], [0]);
        var twoDimensional = forward with { Name = "Sprite", LightMode = "Universal2D" };
        var unlit = forward with { Name = "Unlit", LightMode = "SRPDefaultUnlit" };
        Assert.Same(twoDimensional, UrpRenderPipelineProvider.Select2DPass([forward, unlit, twoDimensional]));
        Assert.Same(unlit, UrpRenderPipelineProvider.Select2DPass([forward, unlit]));
        Assert.Null(UrpRenderPipelineProvider.Select2DPass([forward]));
    }

    [Fact]
    public void EmptyMeshSlotAllowsFullScenePreviewButAnUnresolvedMeshDoesNot()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "levelA");
        var mesh = CreateUnitCubeMesh(file, 100, "Cube");
        long id = 1;
        var go = CreateRenderedGo(file, ref id, "Navigation", mesh, default, out _);
        go.m_IsActive = false;
        foreach (long meshPathId in new long[] { 0, 200 })
        {
            go.m_MeshFilter!.m_Mesh = new(0, meshPathId, file);
            var eager = Scene3DSceneBuilder.BuildFromRootGameObjects([go], "Scene");
            var streamed = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
                manager, null, [go], "Scene", true, 0, _ => null, (_, _) => false)!;
            var bytes = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(streamed, out _);
            var cached = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(
                SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(bytes, "levelA")!);
            foreach (var scene in new[] { eager, streamed, cached })
            {
                Assert.Empty(scene.Items);
                Assert.Equal(meshPathId == 0, scene.CanPreview(entireScene: true, reportedRendererCount: 1));
                Assert.False(scene.CanPreview(entireScene: false, reportedRendererCount: 1));
                Assert.False(scene.CanPreview(entireScene: true, reportedRendererCount: 2));
            }
        }
    }

    [Fact]
    public void SceneCameraChoices_WorkWithoutUrpAndSurviveTheLayoutCache()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "levelA");
        file.m_Types = [new() { classID = (int)ClassIDType.GameObject }, new() { classID = (int)ClassIDType.Camera }];
        long id = 1;
        var parent = CreateGoWithTransform(file, ref id, "Rig", new(3, 0, 0), new(0, 0, 0, 1), new(2, 1, 1), out var rig);
        foreach (var (active, localX) in new[] { (true, 1f), (true, 2f), (false, 3f) })
        {
            var go = CreateGoWithTransform(file, ref id, "Lens", new(localX, 2, 3), new(0, 0, 0, 1), new(1, 1, 1), out var transform);
            transform.m_Father = new(0, rig.m_PathID, file);
            var camera = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
            camera.assetsFile = file;
            camera.m_PathID = id++;
            camera.m_GameObject = new(0, go.m_PathID, file);
            camera.m_Enabled = active ? (byte)1 : (byte)0;
            camera.m_FieldOfView = 45;
            camera.m_Orthographic = !active;
            camera.m_OrthographicSize = 4;
            camera.m_NearClipPlane = 0.25f;
            camera.m_FarClipPlane = 100;
            camera.m_CullingMask = active ? 2u : 4u;
            file.AddObject(camera);
            file.m_Objects.Add(new() { classID = (int)ClassIDType.Camera, m_PathID = camera.m_PathID });
        }
        var scene = Scene3DSceneBuilder.BuildFromSerializedFiles([file], parent.m_Name);
        var bytes = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(scene, out _);
        var cached = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(bytes, "levelA")!);
        Assert.False(cached.Environment!.UsesUniversalPipeline);
        Assert.Equal(scene.Environment!.Cameras, cached.Environment.Cameras);
        var vm = new Scene3DPreviewViewModel(() => true);
        vm.LoadSnapshot(cached, "player");
        Assert.True(vm.IsStudioCamera);
        Assert.Equal(4, vm.CameraChoices.Count);
        Assert.Equal(4, vm.CameraChoices.Select(c => c.Label).Distinct().Count());
        vm.SelectedCamera = vm.CameraChoices[1];
        var first = vm.SelectedCamera.Camera!;
        Assert.True(first.IsActive);
        vm.SelectedCamera = vm.CameraChoices[2];
        Assert.True(vm.SelectedCamera.Camera!.IsActive);
        Assert.NotEqual(first.View, vm.SelectedCamera.Camera.View);
        vm.SelectedCamera = vm.CameraChoices[3];
        var selected = vm.SelectedCamera.Camera!;
        Assert.False(selected.IsActive);
        Assert.Equal(new System.Numerics.Vector3(-9, 2, 3), selected.PositionRH);
        Assert.Equal(2, Assert.Single(vm.CreateFilterOptions().VisibleLayers!));
        var projection = selected.Projection(2);
        Assert.Equal(1f / 8, projection.M11);
        Assert.Equal(1f / 4, projection.M22);
        var (_, d3dProjection, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(selected.View, projection, selected.PositionRH);
        Assert.Equal(new System.Numerics.Vector4(8f, 4f, 0f, 1f), PipelineUniformContext.OrthographicParameters(d3dProjection));
        var planes = UrpRenderPipelineProvider.ResolveProjectionParameters(d3dProjection);
        Assert.Equal(selected.NearClip, planes.Near, 4);
        Assert.Equal(selected.FarClip, planes.Far, 4);

        vm.ClearScene();
        vm.LoadSnapshot(new() { SceneTitle = "Camera-free scene" }, "player");
        Assert.True(vm.IsStudioCamera);
        vm.SelectedCamera = vm.CameraChoices.Single(c => c.Camera == selected);
        Assert.False(vm.SelectedCamera.FromCurrentScene);
        vm.LoadSnapshot(new(), "another player");
        Assert.Single(vm.CameraChoices);
        Assert.True(vm.IsStudioCamera);
    }

    private static SerializedFile CreateSyntheticSerializedFile(
        AssetsManager manager,
        string fileName,
        int[]? version = null,
        SerializedFileFormatVersion formatVersion = SerializedFileFormatVersion.LargeFilesSupport)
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
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.version = version ?? new[] { 2022, 3, 56, 1 };
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = formatVersion };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static ObjectReader CreateObjectReader(
        SerializedFile sf,
        ClassIDType classId,
        long pathId,
        byte[] payload,
        TypeTree? typeTree = null)
    {
        var ms = new MemoryStream(payload);
        var binReader = new EndianBinaryReader(ms, EndianType.LittleEndian);
        var objInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)payload.Length,
            classID = (int)classId,
            typeID = (int)classId,
            m_PathID = pathId,
            serializedType = typeTree != null ? new SerializedType { classID = (int)classId, m_Type = typeTree } : null
        };
        return new ObjectReader(binReader, sf, objInfo);
    }

    private static void WriteAligned(BinaryWriter bw)
    {
        long mod = bw.BaseStream.Position % 4;
        if (mod != 0)
        {
            for (long i = 0; i < 4 - mod; i++)
            {
                bw.Write((byte)0);
            }
        }
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        WriteAligned(bw);
    }

    private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
    {
        bw.Write(fileId);
        bw.Write(pathId);
    }

    private static void WriteColor(BinaryWriter bw, float r, float g, float b, float a)
    {
        bw.Write(r);
        bw.Write(g);
        bw.Write(b);
        bw.Write(a);
    }

    private static void WriteVec3(BinaryWriter bw, float x, float y, float z)
    {
        bw.Write(x);
        bw.Write(y);
        bw.Write(z);
    }

    private static void WriteVec4(BinaryWriter bw, float x, float y, float z, float w)
    {
        bw.Write(x);
        bw.Write(y);
        bw.Write(z);
        bw.Write(w);
    }

    private static TypeTreeNode Node(int level, string type, string name, int metaFlag = 0) => new()
    {
        m_Level = level,
        m_Type = type,
        m_Name = name,
        m_MetaFlag = metaFlag
    };

    private static void AddColorNodes(List<TypeTreeNode> nodes, int level, string name)
    {
        nodes.Add(Node(level, "ColorRGBA", name));
        nodes.Add(Node(level + 1, "float", "r"));
        nodes.Add(Node(level + 1, "float", "g"));
        nodes.Add(Node(level + 1, "float", "b"));
        nodes.Add(Node(level + 1, "float", "a"));
    }

    private static void AddPPtrNodes(List<TypeTreeNode> nodes, int level, string type, string name)
    {
        nodes.Add(Node(level, type, name));
        nodes.Add(Node(level + 1, "int", "m_FileID"));
        nodes.Add(Node(level + 1, "SInt64", "m_PathID"));
    }

    private static void AddShNodes(List<TypeTreeNode> nodes, int level, string name)
    {
        nodes.Add(Node(level, "SphericalHarmonicsL2", name));
        for (int i = 0; i < 27; i++)
        {
            string key = i < 10 ? $"sh[ {i}]" : $"sh[{i}]";
            nodes.Add(Node(level + 1, "float", key));
        }
    }

    private static void AddVec3Nodes(List<TypeTreeNode> nodes, int level, string name)
    {
        nodes.Add(Node(level, "Vector3f", name));
        nodes.Add(Node(level + 1, "float", "x"));
        nodes.Add(Node(level + 1, "float", "y"));
        nodes.Add(Node(level + 1, "float", "z"));
    }

    private static void AddVec4Nodes(List<TypeTreeNode> nodes, int level, string name)
    {
        nodes.Add(Node(level, "Vector4f", name));
        nodes.Add(Node(level + 1, "float", "x"));
        nodes.Add(Node(level + 1, "float", "y"));
        nodes.Add(Node(level + 1, "float", "z"));
        nodes.Add(Node(level + 1, "float", "w"));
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

    [Fact]
    public void SphericalHarmonicsL2_ToUnityShaderVectors_MatchesExactUnityConstantsAndEvaluatesConstantAmbient()
    {
        var sh = new float[27];
        for (int i = 0; i < 27; i++)
        {
            sh[i] = (i + 1) * 0.1f;
        }

        var probe = new SphericalHarmonicsL2(sh);
        Assert.True(probe.IsValid);
        Assert.Equal(0.1f, probe[0], 5);
        Assert.Equal(1.0f, probe[1, 0], 5);
        Assert.Equal(2.7f, probe[2, 8], 5);

        var vecs = probe.ToUnityShaderVectors();
        Assert.Equal(sh[3], vecs.ShAr.X, 5);
        Assert.Equal(sh[1], vecs.ShAr.Y, 5);
        Assert.Equal(sh[2], vecs.ShAr.Z, 5);
        Assert.Equal(sh[0] - sh[6], vecs.ShAr.W, 5);

        Assert.Equal(sh[4], vecs.ShBr.X, 5);
        Assert.Equal(sh[5], vecs.ShBr.Y, 5);
        Assert.Equal(3f * sh[6], vecs.ShBr.Z, 5);
        Assert.Equal(sh[7], vecs.ShBr.W, 5);

        Assert.Equal(sh[8], vecs.ShC.X, 5);
        Assert.Equal(sh[17], vecs.ShC.Y, 5);
        Assert.Equal(sh[26], vecs.ShC.Z, 5);
        Assert.Equal(1f, vecs.ShC.W, 5);

        // Constant white (1, 1, 1) Unity serialized ambient probe (sh[c,0] = 1, sh[c,1..8] = 0)
        // must evaluate directly to (1, 1, 1) in HLSL SampleSH9 for any unit normal (no double C0..C4 scaling).
        var white = new float[27];
        white[0] = 1f;
        white[9] = 1f;
        white[18] = 1f;
        var whiteVecs = SphericalHarmonicsL2.ToUnityShaderVectors(white);
        var n = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0.3f, 0.8f, -0.5f));
        var n4 = new System.Numerics.Vector4(n, 1f);
        Assert.Equal(1f, System.Numerics.Vector4.Dot(whiteVecs.ShAr, n4), 5);
        Assert.Equal(1f, System.Numerics.Vector4.Dot(whiteVecs.ShAg, n4), 5);
        Assert.Equal(1f, System.Numerics.Vector4.Dot(whiteVecs.ShAb, n4), 5);

        // Constant ambient color (0.4, 0.5, 0.6) encoded in Unity premultiplied L0 evaluates directly back to (0.4, 0.5, 0.6).
        var flat = new float[27];
        flat[0] = 0.4f;
        flat[9] = 0.5f;
        flat[18] = 0.6f;
        var flatVecs = SphericalHarmonicsL2.ToUnityShaderVectors(flat);
        Assert.Equal(0.4f, System.Numerics.Vector4.Dot(flatVecs.ShAr, n4), 4);
        Assert.Equal(0.5f, System.Numerics.Vector4.Dot(flatVecs.ShAg, n4), 4);
        Assert.Equal(0.6f, System.Numerics.Vector4.Dot(flatVecs.ShAb, n4), 4);
    }

    [Fact]
    public void RenderSettings_BinaryAndTypeTreeParsing_ExtractsFullEnvironmentAndCustomReflectionAliases()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "level0", version: [2022, 3, 20, 1]);

        // Unity 2022.3 player layout.
        byte[] binaryBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(true); WriteAligned(bw); // m_Fog
            WriteColor(bw, 0.25f, 0.35f, 0.45f, 1f); // m_FogColor
            bw.Write(1); // m_FogMode = Linear
            bw.Write(0.025f); // m_FogDensity
            bw.Write(15f); // m_LinearFogStart
            bw.Write(240f); // m_LinearFogEnd
            WriteColor(bw, 0.4f, 0.5f, 0.8f, 1f); // m_AmbientSkyColor
            WriteColor(bw, 0.3f, 0.35f, 0.4f, 1f); // m_AmbientEquatorColor
            WriteColor(bw, 0.1f, 0.08f, 0.06f, 1f); // m_AmbientGroundColor
            bw.Write(1.35f); // m_AmbientIntensity
            bw.Write(0); // m_AmbientMode = Skybox
            WriteColor(bw, 0.22f, 0.28f, 0.44f, 1f); // m_SubtractiveShadowColor
            WritePPtr(bw, 0, 501); // m_SkyboxMaterial
            bw.Write(0.6f); // m_HaloStrength
            bw.Write(1.2f); // m_FlareStrength
            bw.Write(3.5f); // m_FlareFadeSpeed
            WritePPtr(bw, 0, 502); // m_HaloTexture
            WritePPtr(bw, 0, 503); // m_SpotCookie
            bw.Write(1); // m_DefaultReflectionMode = Custom
            bw.Write(256); // m_DefaultReflectionResolution
            bw.Write(2); // m_ReflectionBounces
            bw.Write(0.85f); // m_ReflectionIntensity
            WritePPtr(bw, 0, 504); // m_CustomReflectionTexture
            for (int i = 0; i < 27; i++) bw.Write((i + 1) * 0.05f); // m_AmbientProbe
            WritePPtr(bw, 0, 506); // m_GeneratedSkyboxReflection
            WritePPtr(bw, 0, 505); // m_Sun
            WriteColor(bw, 0.33f, 0.44f, 0.55f, 1f); // m_IndirectSpecularColor
            bw.Write(true); // m_UseRadianceAmbientProbe
            binaryBytes = ms.ToArray();
        }

        var obj = AssetsManager.CreateObjectFromReader(CreateObjectReader(sf, ClassIDType.RenderSettings, 104, binaryBytes));
        var rs = Assert.IsType<RenderSettings>(obj);
        Assert.False(rs.IsTruncated);
        Assert.True(rs.m_Fog);
        Assert.Equal(1, rs.m_FogMode);
        Assert.Equal(0.25f, rs.m_FogColor.R, 4);
        Assert.Equal(15f, rs.m_LinearFogStart, 4);
        Assert.Equal(240f, rs.m_LinearFogEnd, 4);
        Assert.Equal(1.35f, rs.m_AmbientIntensity, 4);
        Assert.Equal(501L, rs.m_SkyboxMaterial!.m_PathID);
        Assert.Equal(1, rs.m_DefaultReflectionMode);
        Assert.Equal(256, rs.m_DefaultReflectionResolution);
        Assert.Equal(2, rs.m_ReflectionBounces);
        Assert.Equal(0.85f, rs.m_ReflectionIntensity, 4);
        Assert.Equal(504L, rs.m_CustomReflection!.m_PathID);
        Assert.Equal(505L, rs.m_Sun!.m_PathID);
        Assert.True(rs.m_UseRadianceAmbientProbe);
        Assert.True(rs.m_AmbientProbe.HasValue && rs.m_AmbientProbe.Value.IsValid);
        Assert.Equal(1.35f, rs.m_AmbientProbe.Value[26], 4);
        Assert.Equal(506L, rs.m_GeneratedSkyboxReflection!.m_PathID);

        // 2) TypeTree path with Unity 2022.1+ m_CustomReflectionTexture + sh[ 0]..sh[26]
        var ttNodes = new List<TypeTreeNode>
        {
            Node(0, "RenderSettings", "Base"),
            Node(1, "bool", "m_Fog", 0x4000)
        };
        AddColorNodes(ttNodes, 1, "m_FogColor");
        ttNodes.Add(Node(1, "int", "m_FogMode"));
        ttNodes.Add(Node(1, "float", "m_FogDensity"));
        AddPPtrNodes(ttNodes, 1, "PPtr<Material>", "m_SkyboxMaterial");
        AddPPtrNodes(ttNodes, 1, "PPtr<Texture>", "m_CustomReflectionTexture");
        AddPPtrNodes(ttNodes, 1, "PPtr<Light>", "m_Sun");
        AddShNodes(ttNodes, 1, "m_AmbientProbe");
        var typeTree = new TypeTree { m_Nodes = ttNodes };

        byte[] ttBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(true); WriteAligned(bw);
            WriteColor(bw, 0.7f, 0.6f, 0.5f, 1f);
            bw.Write(3);
            bw.Write(0.04f);
            WritePPtr(bw, 0, 777);
            WritePPtr(bw, 0, 888);
            WritePPtr(bw, 0, 999);
            for (int i = 0; i < 27; i++) bw.Write((i + 1) * 0.25f);
            ttBytes = ms.ToArray();
        }

        var rsTt = new RenderSettings(CreateObjectReader(sf, ClassIDType.RenderSettings, 105, ttBytes, typeTree));
        Assert.False(rsTt.IsTruncated);
        Assert.True(rsTt.m_Fog);
        Assert.Equal(0.7f, rsTt.m_FogColor.R, 4);
        Assert.Equal(777L, rsTt.m_SkyboxMaterial!.m_PathID);
        Assert.Equal(888L, rsTt.m_CustomReflection!.m_PathID);
        Assert.Equal(999L, rsTt.m_Sun!.m_PathID);
        Assert.True(rsTt.m_AmbientProbe.HasValue && rsTt.m_AmbientProbe.Value.IsValid);
        Assert.Equal(0.25f, rsTt.m_AmbientProbe.Value[0], 4);
        Assert.Equal(6.75f, rsTt.m_AmbientProbe.Value[26], 4);
    }

    [Theory]
    [InlineData(0, 21, false, false)]
    [InlineData(0, 22, true, false)]
    [InlineData(3, 0, true, false)]
    [InlineData(6, 0, true, true)]
    public void LightmapSettingsReadsUnity6SceneReferences(int minor, int patch, bool hasBakeMode, bool hasCahMap)
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level3", version: [6000, minor, patch, 1]);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(1);
        writer.Write(new byte[48]);
        writer.Write(new byte[16]);
        if (hasCahMap)
        {
            writer.Write(1);
            writer.Write(new byte[16]);
            WriteAlignedString(writer, "bin");
            writer.Write(new byte[16]);
        }
        if (hasBakeMode) writer.Write(2);
        WritePPtr(writer, 2, 80);
        writer.Write(2);
        WritePPtr(writer, 2, 35); WritePPtr(writer, 2, 21); WritePPtr(writer, 0, 0);
        WritePPtr(writer, 2, 13); WritePPtr(writer, 2, 27); WritePPtr(writer, 0, 0);
        writer.Write(1);
        writer.Write(new byte[20]);
        WritePPtr(writer, 1, 17);

        var settings = new LightmapSettings(CreateObjectReader(file, ClassIDType.LightmapSettings, 157, stream.ToArray()));
        Assert.False(settings.IsTruncated);
        Assert.Equal(2, settings.m_LightProbes!.m_FileID);
        Assert.Equal(80L, settings.m_LightProbes.m_PathID);
        Assert.Equal(2, settings.m_Lightmaps.Length);
        Assert.Equal(35L, settings.m_Lightmaps[0].m_Lightmap!.m_PathID);
        Assert.Equal(27L, settings.m_Lightmaps[1].m_DirLightmap!.m_PathID);
        Assert.Equal(1, settings.m_LightmapsMode);
        Assert.False(settings.m_UseShadowmask);
    }

    [Fact]
    public void LightmapSettings_And_LightProbes_BinaryParsing_ExtractsLightmapsAndBakedCoefficients()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "level0", version: [2019, 4, 41, 1]);

        byte[] lmBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            // Empty m_EnlightenSceneMapping (5 zero-length vectors)
            bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            WritePPtr(bw, 0, 3001); // m_LightProbes
            bw.Write(2); // 2 lightmaps
            WritePPtr(bw, 0, 4001); WritePPtr(bw, 0, 4002); WritePPtr(bw, 0, 4003);
            WritePPtr(bw, 0, 4011); WritePPtr(bw, 0, 0);    WritePPtr(bw, 0, 4013);
            bw.Write(1); // m_LightmapsMode = CombinedDirectional
            bw.Write(1f); bw.Write(1f); bw.Write(1f); bw.Write(0u); bw.Write(true); bw.Write(false); WriteAligned(bw);
            bw.Write(true); WriteAligned(bw); // m_UseShadowmask
            lmBytes = ms.ToArray();
        }

        var lms = Assert.IsType<LightmapSettings>(
            AssetsManager.CreateObjectFromReader(CreateObjectReader(sf, ClassIDType.LightmapSettings, 157, lmBytes)));
        Assert.False(lms.IsTruncated);
        Assert.Equal(3001L, lms.m_LightProbes!.m_PathID);
        Assert.Equal(2, lms.m_Lightmaps.Length);
        Assert.Equal(4001L, lms.m_Lightmaps[0].m_Lightmap!.m_PathID);
        Assert.Equal(4002L, lms.m_Lightmaps[0].m_DirLightmap!.m_PathID);
        Assert.Equal(4003L, lms.m_Lightmaps[0].m_ShadowMask!.m_PathID);
        Assert.Equal(4011L, lms.m_Lightmaps[1].m_Lightmap!.m_PathID);
        Assert.Equal(0L, lms.m_Lightmaps[1].m_DirLightmap!.m_PathID);
        Assert.Equal(1, lms.m_LightmapsMode);
        Assert.True(lms.m_UseShadowmask);

        sf.version = [2022, 3, 20, 1];
        byte[] lpBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            WriteAlignedString(bw, "SceneLightProbes");
            bw.Write(0); // m_Tetrahedra
            bw.Write(0); // m_HullRays
            bw.Write(0); // m_ProbeSets
            bw.Write(2); // m_Positions count
            WriteVec3(bw, 1f, 2f, 3f);
            WriteVec3(bw, -4f, 5f, 6f);
            bw.Write(0); // m_NonTetrahedralizedProbeSetIndexMap
            bw.Write(2); // m_BakedCoefficients count
            for (int c = 0; c < 2; c++)
                for (int i = 0; i < 27; i++)
                    bw.Write((c + 1) * 0.5f + i * 0.01f);
            bw.Write(1); // m_BakedLightOcclusion count
            bw.Write(4); bw.Write(0); bw.Write(1); bw.Write(-1); bw.Write(-1);
            bw.Write(4); bw.Write(1f); bw.Write(0.5f); bw.Write(0f); bw.Write(0f);
            bw.Write(4); bw.Write((sbyte)0); bw.Write((sbyte)1); bw.Write((sbyte)-1); bw.Write((sbyte)-1);
            WriteAligned(bw);
            lpBytes = ms.ToArray();
        }

        var lp = Assert.IsType<LightProbes>(
            AssetsManager.CreateObjectFromReader(CreateObjectReader(sf, ClassIDType.LightProbes, 3001, lpBytes)));
        Assert.False(lp.IsTruncated);
        Assert.Equal("SceneLightProbes", lp.m_Name);
        Assert.Equal(2, lp.m_Positions.Length);
        Assert.Equal(new AssetStudio.Vector3(-4f, 5f, 6f), lp.m_Positions[1]);
        Assert.Equal(2, lp.m_BakedCoefficients.Length);
        Assert.Equal(0.5f, lp.m_BakedCoefficients[0][0], 4);
        Assert.Equal(1.26f, lp.m_BakedCoefficients[1][26], 4);
        Assert.Single(lp.m_BakedLightOcclusion);
        Assert.Equal(0.5f, lp.m_BakedLightOcclusion[0].m_Occlusion[1], 4);
    }

    [Fact]
    public void ReflectionProbe_And_Cubemap_InstantiateAcrossModernUnityVersionsAndResolveCubemapPPtr()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-env-modern", version: [6000, 0, 32, 1]);

        byte[] rpBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            WritePPtr(bw, 0, 900); // m_GameObject
            bw.Write((byte)1); WriteAligned(bw); // m_Enabled
            bw.Write(0); // m_Type
            bw.Write(2); // m_Mode = Custom
            bw.Write(0); // m_RefreshMode
            bw.Write(0); // m_TimeSlicingMode
            bw.Write(256); // m_Resolution
            bw.Write(0); // m_UpdateFrequency
            WriteVec3(bw, 12f, 8f, 16f); // m_BoxSize
            WriteVec3(bw, 2f, 1f, -3f); // m_BoxOffset
            bw.Write(0.3f); bw.Write(500f); bw.Write(100f); // clips + shadowDist
            bw.Write(1u); // m_ClearFlags
            WriteColor(bw, 0.1f, 0.2f, 0.3f, 1f); // m_BackGroundColor
            bw.Write(uint.MaxValue); // m_CullingMask
            bw.Write(1.4f); // m_IntensityMultiplier
            bw.Write(2.5f); // m_BlendDistance
            bw.Write(true); bw.Write(true); bw.Write(false); bw.Write(true); // HDR, BoxProj, RenderDyn, Occlusion
            bw.Write(5); // m_Importance
            WritePPtr(bw, 0, 8100); // m_CustomBakedTexture
            WritePPtr(bw, 0, 8101); // m_BakedTexture
            rpBytes = ms.ToArray();
        }

        var probe = Assert.IsType<ReflectionProbe>(
            AssetsManager.CreateObjectFromReader(CreateObjectReader(sf, ClassIDType.ReflectionProbe, 215, rpBytes)));
        Assert.False(probe.IsTruncated);
        Assert.True(probe.Enabled);
        Assert.Equal(2, probe.m_Mode);
        Assert.Equal(new AssetStudio.Vector3(12f, 8f, 16f), probe.m_BoxSize);
        Assert.Equal(new AssetStudio.Vector3(2f, 1f, -3f), probe.m_BoxOffset);
        Assert.Equal(1.4f, probe.m_IntensityMultiplier, 4);
        Assert.Equal(2.5f, probe.m_BlendDistance, 4);
        Assert.True(probe.m_HDR);
        Assert.True(probe.m_BoxProjection);
        Assert.Equal(5, probe.m_Importance);
        Assert.Equal(8100L, probe.m_CustomBakedTexture!.m_PathID);
        Assert.Equal(8101L, probe.m_BakedTexture!.m_PathID);

        // Cubemap must instantiate across Unity 5.6, 2020.3, 2022.3, and 6000.0 (no broken version whitelist!)
        foreach (var unityVer in new[] { new[] { 5, 6, 7, 1 }, new[] { 2020, 3, 48, 1 }, new[] { 2022, 3, 56, 1 }, new[] { 6000, 0, 32, 1 } })
        {
            var cubeSf = CreateSyntheticSerializedFile(am, $"CAB-cube-{unityVer[0]}", version: unityVer);
            byte[] cubePayload;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                WriteAlignedString(bw, $"SkyCube_{unityVer[0]}");
                if (unityVer[0] >= 2018)
                {
                    if (unityVer[0] < 2023)
                    {
                        bw.Write(4); // m_ForcedFallbackFormat
                        bw.Write(false); // m_DownscaleFallback
                    }
                    if (unityVer[0] >= 2021 || (unityVer[0] == 2020 && unityVer[1] >= 2))
                    {
                        bw.Write(false); // m_IsAlphaChannelOptional
                    }
                    WriteAligned(bw);
                }
                bw.Write(4); // width
                bw.Write(4); // height
                bw.Write(4 * 4 * 4 * 6); // completeImageSize
                if (unityVer[0] >= 2020) bw.Write(0); // m_MipsStripped
                bw.Write((int)TextureFormat.RGBA32);
                bw.Write(1); // m_MipCount
                bw.Write(true); // m_IsReadable
                if (unityVer[0] >= 2020) bw.Write(false); // m_IsPreProcessed
                if (unityVer[0] > 2022 || (unityVer[0] == 2022 && unityVer[1] >= 2))
                {
                    bw.Write(false); WriteAligned(bw);
                    WriteAlignedString(bw, string.Empty);
                }
                else if (unityVer[0] >= 2020)
                {
                    bw.Write(false); // m_IgnoreMasterTextureLimit
                }
                if (unityVer[0] >= 2019) bw.Write(false); // m_StreamingMipmaps
                WriteAligned(bw);
                if (unityVer[0] >= 2019) bw.Write(0); // m_StreamingMipmapsPriority
                bw.Write(6); // m_ImageCount (6 cubemap faces)
                bw.Write(4); // m_TextureDimension (Cube)
                bw.Write(1); bw.Write(1); bw.Write(0f); // GLTextureSettings filter/aniso/mipBias
                if (unityVer[0] >= 2017) { bw.Write(1); bw.Write(1); bw.Write(1); } else { bw.Write(1); }
                bw.Write(0); // m_LightmapFormat
                bw.Write(1); // m_ColorSpace
                if (unityVer[0] > 2020 || (unityVer[0] == 2020 && unityVer[1] >= 2)) { bw.Write(0); WriteAligned(bw); } // m_PlatformBlob
                bw.Write(4 * 4 * 4 * 6); // image_data_size
                bw.Write(new byte[4 * 4 * 4 * 6]);
                cubePayload = ms.ToArray();
            }

            var created = AssetsManager.CreateObjectFromReader(CreateObjectReader(cubeSf, ClassIDType.Cubemap, 8900, cubePayload));
            var cubemap = Assert.IsType<Cubemap>(created);
            Assert.False(cubemap.IsTruncated);
            Assert.Equal($"SkyCube_{unityVer[0]}", cubemap.m_Name);
            Assert.Equal(4, cubemap.Image.m_Width);
            Assert.Equal(6, cubemap.Image.m_ImageCount);
            Assert.Equal(4, cubemap.Image.m_TextureDimension);
        }

        // Corrupt/truncated Cubemap degrades cleanly without throwing
        byte[] corruptCube;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            WriteAlignedString(bw, "BrokenCube");
            bw.Write(false); WriteAligned(bw); // Texture header for 6000.0
            bw.Write(16); // truncated right after width
            corruptCube = ms.ToArray();
        }
        var degradedCube = Assert.IsType<Cubemap>(
            AssetsManager.CreateObjectFromReader(CreateObjectReader(sf, ClassIDType.Cubemap, 8999, corruptCube)));
        Assert.True(degradedCube.IsTruncated);
        Assert.NotNull(degradedCube.Image);

        // ResolveTextureUniqueId resolves Cubemap PPtrs (does NOT reject non-Texture2D!)
        sf.m_Externals.Add(new FileIdentifier { fileName = "CAB-cubelib", pathName = "archive:/CAB-cubelib/CAB-cubelib" });
        var resolvedCubeUid = Scene3DStreamingSceneAssembler.ResolveTextureUniqueId(sf, fileId: 1, pathId: 8900L, am);
        Assert.Equal("CAB-cubelib#8900", resolvedCubeUid);
    }

    [Theory]
    [InlineData(2022, 3)]
    [InlineData(6000, 4)]
    public void Light_And_Renderer_BinaryAndTypeTree_ExtractAllExtendedLightingLightmapAndProbeFields(int major, int minor)
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-light-renderer", version: [2022, 3, 20, 1]);

        var lightFile = CreateSyntheticSerializedFile(am, "lights", version: [major, minor, 0, 1]);
        byte[] lightBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            WritePPtr(bw, 0, 100); // m_GameObject
            bw.Write((byte)1); WriteAligned(bw); // m_Enabled
            bw.Write((int)LightType.Spot); // m_Type
            if (major == 2022) bw.Write(0); // m_Shape
            WriteColor(bw, 1f, 0.95f, 0.85f, 1f); // m_Color
            bw.Write(3.5f); // m_Intensity
            bw.Write(25f); // m_Range
            bw.Write(48f); // m_SpotAngle
            bw.Write(22f); // m_InnerSpotAngle
            bw.Write(10f); // m_CookieSize
            if (major == 6000) bw.Write(6f); // m_CookieSize2D.y
            // ShadowSettings
            bw.Write(2); // Soft
            bw.Write(3); // VeryHigh
            bw.Write(-1); // CustomRes
            bw.Write(0.85f); // Strength
            bw.Write(0.03f); // Bias
            bw.Write(0.35f); // NormalBias
            bw.Write(0.15f); // NearPlane
            for (int m = 0; m < 16; m++) bw.Write(0f); // CullingMatrixOverride
            bw.Write(false); WriteAligned(bw); // UseCullingMatrixOverride
            WritePPtr(bw, 0, 7001); // m_Cookie
            bw.Write(true); WriteAligned(bw); // m_DrawHalo
            // m_BakingOutput
            bw.Write(2); bw.Write(1); bw.Write(2); bw.Write(1); bw.Write(true); WriteAligned(bw);
            WritePPtr(bw, 0, 0); // m_Flare
            bw.Write(1); // m_RenderMode
            bw.Write(0x00FFu); // m_CullingMask
            bw.Write(0x3u); // m_RenderingLayerMask
            bw.Write(2); // m_Lightmapping = Mixed
            bw.Write(1); // m_LightShadowCasterMode
            bw.Write(2f); bw.Write(4f); // m_AreaSize
            bw.Write(1.75f); // m_BounceIntensity
            bw.Write(3200f); // m_ColorTemperature
            bw.Write(true); WriteAligned(bw); // m_UseColorTemperature
            WriteVec4(bw, 0f, 0f, 0f, 0f); bw.Write(false); // BoundingSphereOverride
            bw.Write(true); // UseViewFrustumForShadowCasterCull
            if (major == 6000) bw.Write(false); // m_ForceVisible
            WriteAligned(bw);
            if (major == 6000)
            {
                bw.Write(0.5f); // m_ShapeRadius
                bw.Write(1); // m_LightUnit
                bw.Write(1f); // m_LuxAtDistance
                bw.Write(false); WriteAligned(bw); // m_EnableSpotReflector
            }
            lightBytes = ms.ToArray();
        }

        var light = Assert.IsType<Light>(
            AssetsManager.CreateObjectFromReader(CreateObjectReader(lightFile, ClassIDType.Light, 108, lightBytes)));
        Assert.False(light.IsTruncated);
        Assert.Equal(LightType.Spot, light.m_Type);
        Assert.Equal(3.5f, light.m_Intensity);
        Assert.Equal(25f, light.m_Range);
        if (major == 6000)
        {
            Assert.Equal(new AssetStudio.Vector2(10f, 6f), light.m_CookieSize2D);
            Assert.Equal(0.5f, light.m_ShapeRadius);
        }
        Assert.Equal(48f, light.m_SpotAngle, 4);
        Assert.Equal(22f, light.m_InnerSpotAngle, 4);
        Assert.Equal(7001L, light.m_Cookie!.m_PathID);
        Assert.True(light.m_DrawHalo);
        Assert.Equal(2, light.m_BakingOutput.m_ProbeOcclusionLightIndex);
        Assert.Equal(1, light.m_BakingOutput.m_OcclusionMaskChannel);
        Assert.True(light.m_BakingOutput.m_IsBaked);
        Assert.Equal(1, light.m_RenderMode);
        Assert.Equal(0x00FFu, light.m_CullingMask);
        Assert.Equal(0x3u, light.m_RenderingLayerMask);
        Assert.Equal(2, light.m_Lightmapping);
        Assert.Equal(new AssetStudio.Vector2(2f, 4f), light.m_AreaSize);
        Assert.Equal(1.75f, light.m_BounceIntensity, 4);
        Assert.Equal(3200f, light.m_ColorTemperature, 4);
        Assert.True(light.m_UseColorTemperature);

        // Renderer TypeTree population (checking m_LightmapScaleOffset alias + probe/shadow fields)
        var ttNodes = new List<TypeTreeNode>
        {
            Node(0, "MeshRenderer", "Base")
        };
        AddPPtrNodes(ttNodes, 1, "PPtr<GameObject>", "m_GameObject");
        ttNodes.Add(Node(1, "bool", "m_Enabled"));
        ttNodes.Add(Node(1, "UInt8", "m_CastShadows"));
        ttNodes.Add(Node(1, "UInt8", "m_ReceiveShadows"));
        ttNodes.Add(Node(1, "UInt8", "m_StaticShadowCaster"));
        ttNodes.Add(Node(1, "UInt8", "m_LightProbeUsage"));
        ttNodes.Add(Node(1, "UInt8", "m_ReflectionProbeUsage", 0x4000));
        ttNodes.Add(Node(1, "unsigned int", "m_RenderingLayerMask"));
        ttNodes.Add(Node(1, "UInt16", "m_LightmapIndex"));
        ttNodes.Add(Node(1, "UInt16", "m_LightmapIndexDynamic"));
        AddVec4Nodes(ttNodes, 1, "m_LightmapScaleOffset");
        AddVec4Nodes(ttNodes, 1, "m_LightmapScaleOffsetDynamic");
        AddPPtrNodes(ttNodes, 1, "PPtr<Transform>", "m_ProbeAnchor");
        var mrTypeTree = new TypeTree { m_Nodes = ttNodes };

        byte[] mrBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            WritePPtr(bw, 0, 100);
            bw.Write(true);
            bw.Write((byte)2); // TwoSided
            bw.Write((byte)1); // ReceiveShadows
            bw.Write((byte)1); // StaticShadowCaster
            bw.Write((byte)2); // LightProbeUsage
            bw.Write((byte)3); WriteAligned(bw); // ReflectionProbeUsage
            bw.Write(5u); // RenderingLayerMask
            bw.Write((ushort)3); // LightmapIndex
            bw.Write((ushort)1); // LightmapIndexDynamic
            WriteVec4(bw, 0.5f, 0.5f, 0.25f, 0.75f);
            WriteVec4(bw, 0.25f, 0.25f, 0.1f, 0.2f);
            WritePPtr(bw, 0, 999);
            mrBytes = ms.ToArray();
        }

        // Force TypeTree fallback by passing a truncated-for-binary-probe TypeTree payload
        var mrReader = CreateObjectReader(sf, ClassIDType.MeshRenderer, 200, mrBytes, mrTypeTree);
        var mr = new MeshRenderer(mrReader);
        Assert.True(mr.UsedTypeTreeFallback);
        Assert.Equal((byte)2, mr.m_CastShadows);
        Assert.Equal((byte)1, mr.m_ReceiveShadows);
        Assert.Equal((byte)1, mr.m_StaticShadowCaster);
        Assert.Equal((byte)2, mr.m_LightProbeUsage);
        Assert.Equal((byte)3, mr.m_ReflectionProbeUsage);
        Assert.Equal(5u, mr.m_RenderingLayerMask);
        Assert.Equal((ushort)3, mr.m_LightmapIndex);
        Assert.Equal((ushort)1, mr.m_LightmapIndexDynamic);
        Assert.Equal(new AssetStudio.Vector4(0.5f, 0.5f, 0.25f, 0.75f), mr.m_LightmapTilingOffset);
        Assert.Equal(new AssetStudio.Vector4(0.25f, 0.25f, 0.1f, 0.2f), mr.m_LightmapTilingOffsetDynamic);
        Assert.Equal(999L, mr.m_ProbeAnchor!.m_PathID);
    }

    [Fact]
    public void Scene3DExtraction_ExtractsEnvironmentLightmapsProbesSpotDirectionSunPinningShadowsOnlyAndZeroObjectRetention()
    {
        // Materialization & compatibility checks
        var waveATypes = Scene3DStreamingSceneAssembler.CreateWaveASceneGraphTypes();
        Assert.Contains(ClassIDType.RenderSettings, waveATypes);
        Assert.Contains(ClassIDType.LightmapSettings, waveATypes);
        Assert.Contains(ClassIDType.ReflectionProbe, waveATypes);
        Assert.Contains(ClassIDType.Light, waveATypes);

        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.RenderSettings, typeof(RenderSettings)));
        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.LightmapSettings, typeof(LightmapSettings)));
        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.LightProbes, typeof(LightProbes)));
        Assert.True(Scene3DEphemeralBundleScope.IsClassIdCompatibleWithType(ClassIDType.ReflectionProbe, typeof(ReflectionProbe)));

        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-full-env");
        var cube = CreateUnitCubeMesh(sf, 100, "StageCube");
        long nextId = 200;

        // Sun light (dimmer than SecondDir, but pinned by RenderSettings.m_Sun!)
        var sunLightGo = CreateGoWithTransform(sf, ref nextId, "DesignatedSun",
            new AssetStudio.Vector3(0f, 10f, 0f), new AssetStudio.Quaternion(0f, 0f, 0f, 1f), new AssetStudio.Vector3(1f, 1f, 1f),
            out var sunTr);
        var sunLight = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        sunLight.assetsFile = sf; sunLight.m_PathID = nextId++; sunLight.type = ClassIDType.Light;
        sunLight.m_GameObject = new PPtr<GameObject>(0, sunLightGo.m_PathID, sf);
        sunLight.m_Enabled = 1; sunLight.m_Type = LightType.Directional;
        sunLight.m_Color = new Color(1f, 0.9f, 0.8f, 1f); sunLight.m_Intensity = 0.8f;
        sunLight.m_Shadows = new ShadowSettings { m_Type = 2, m_Strength = 0.9f, m_Bias = 0.04f, m_NormalBias = 0.35f, m_NearPlane = 0.25f, m_Resolution = 2 };
        sunLight.m_UseColorTemperature = true; sunLight.m_ColorTemperature = 4500f;
        sf.AddObject(sunLight);
        sunLightGo.m_Components = [new PPtr<Component>(0, sunTr.m_PathID, sf), new PPtr<Component>(0, sunLight.m_PathID, sf)];

        // Brighter non-sun directional light
        var otherDirGo = CreateGoWithTransform(sf, ref nextId, "BrightFillDir",
            new AssetStudio.Vector3(0f, 5f, 0f), new AssetStudio.Quaternion(0f, 0f, 0f, 1f), new AssetStudio.Vector3(1f, 1f, 1f),
            out var otherDirTr);
        var otherDir = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        otherDir.assetsFile = sf; otherDir.m_PathID = nextId++; otherDir.type = ClassIDType.Light;
        otherDir.m_GameObject = new PPtr<GameObject>(0, otherDirGo.m_PathID, sf);
        otherDir.m_Enabled = 1; otherDir.m_Type = LightType.Directional;
        otherDir.m_Color = new Color(1f, 1f, 1f, 1f); otherDir.m_Intensity = 2.0f;
        otherDir.m_Shadows = new ShadowSettings();
        sf.AddObject(otherDir);
        otherDirGo.m_Components = [new PPtr<Component>(0, otherDirTr.m_PathID, sf), new PPtr<Component>(0, otherDir.m_PathID, sf)];

        // Spot light rotated +90 deg around Y (LH +Z -> LH +X -> RH -X) at LH (3, 4, 5) -> RH (-3, 4, 5)
        float halfY = MathF.PI / 4f;
        var spotGo = CreateGoWithTransform(sf, ref nextId, "HeroSpot",
            new AssetStudio.Vector3(3f, 4f, 5f), new AssetStudio.Quaternion(0f, MathF.Sin(halfY), 0f, MathF.Cos(halfY)), new AssetStudio.Vector3(1f, 1f, 1f),
            out var spotTr);
        var spotLight = (Light)RuntimeHelpers.GetUninitializedObject(typeof(Light));
        spotLight.assetsFile = sf; spotLight.m_PathID = nextId++; spotLight.type = ClassIDType.Light;
        spotLight.m_GameObject = new PPtr<GameObject>(0, spotGo.m_PathID, sf);
        spotLight.m_Enabled = 1; spotLight.m_Type = LightType.Spot;
        spotLight.m_Color = new Color(0.9f, 0.7f, 0.4f, 1f); spotLight.m_Intensity = 4f; spotLight.m_Range = 18f;
        spotLight.m_SpotAngle = 60f; spotLight.m_InnerSpotAngle = 30f;
        spotLight.m_Shadows = new ShadowSettings { m_Type = 1, m_Strength = 0.75f };
        sf.AddObject(spotLight);
        spotGo.m_Components = [new PPtr<Component>(0, spotTr.m_PathID, sf), new PPtr<Component>(0, spotLight.m_PathID, sf)];

        // ReflectionProbe at LH (10, 2, -4) with 180 deg Y rotation and scale (2, 2, 2)
        var probeGo = CreateGoWithTransform(sf, ref nextId, "CourtyardProbe",
            new AssetStudio.Vector3(10f, 2f, -4f), new AssetStudio.Quaternion(0f, 1f, 0f, 0f), new AssetStudio.Vector3(2f, 2f, 2f),
            out var probeTr);
        var rp = (ReflectionProbe)RuntimeHelpers.GetUninitializedObject(typeof(ReflectionProbe));
        rp.assetsFile = sf; rp.m_PathID = nextId++; rp.type = ClassIDType.ReflectionProbe;
        rp.m_GameObject = new PPtr<GameObject>(0, probeGo.m_PathID, sf);
        rp.m_Enabled = 1; rp.m_Mode = 0; rp.m_BoxSize = new AssetStudio.Vector3(10f, 5f, 8f);
        rp.m_BoxOffset = new AssetStudio.Vector3(1f, 2f, 3f); rp.m_IntensityMultiplier = 1.25f;
        rp.m_BlendDistance = 1.5f; rp.m_BoxProjection = true; rp.m_Importance = 4; rp.m_HDR = true;
        rp.m_BakedTexture = new PPtr<Texture>(0, 9101, sf);
        sf.AddObject(rp);
        probeGo.m_Components = [new PPtr<Component>(0, probeTr.m_PathID, sf), new PPtr<Component>(0, rp.m_PathID, sf)];

        // Normal lightmapped mesh + ShadowsOnly proxy mesh
        var floorGo = CreateRenderedGo(sf, ref nextId, "LightmappedFloor", cube, new AssetStudio.Vector3(0f, 0f, 0f), out var floorMr);
        floorMr.m_CastShadows = Renderer.ShadowCastingModeOn;
        floorMr.m_ReceiveShadows = 1;
        floorMr.m_LightmapIndex = 0;
        floorMr.m_LightmapTilingOffset = new AssetStudio.Vector4(0.5f, 0.5f, 0.1f, 0.2f);
        floorMr.m_ReflectionProbeUsage = 2;
        floorMr.m_LightProbeUsage = 1;
        floorMr.m_RenderingLayerMask = 7u;

        var shadowOnlyGo = CreateRenderedGo(sf, ref nextId, "RoofShadowProxy", cube, new AssetStudio.Vector3(0f, 20f, 0f), out var shadowOnlyMr);
        shadowOnlyMr.m_CastShadows = Renderer.ShadowCastingModeShadowsOnly;

        // Singleton RenderSettings + LightmapSettings (no GameObject!)
        var rs = (RenderSettings)RuntimeHelpers.GetUninitializedObject(typeof(RenderSettings));
        rs.assetsFile = sf; rs.m_PathID = nextId++; rs.type = ClassIDType.RenderSettings;
        rs.m_Fog = true; rs.m_FogMode = 3; rs.m_FogDensity = 0.02f; rs.m_FogColor = new Color(0.6f, 0.7f, 0.8f, 1f);
        rs.m_AmbientMode = 0; rs.m_AmbientIntensity = 1.1f;
        rs.m_SkyboxMaterial = new PPtr<Material>(0, 8001, sf);
        rs.m_Sun = new PPtr<Light>(0, sunLight.m_PathID, sf);
        rs.m_GeneratedSkyboxReflection = new PPtr<Texture>(0, 8002, sf);
        var shCoeffs = new float[27]; shCoeffs[0] = 0.35f; shCoeffs[9] = 0.40f; shCoeffs[18] = 0.50f;
        rs.m_AmbientProbe = new SphericalHarmonicsL2(shCoeffs);
        sf.AddObject(rs);

        var lms = (LightmapSettings)RuntimeHelpers.GetUninitializedObject(typeof(LightmapSettings));
        lms.assetsFile = sf; lms.m_PathID = nextId++; lms.type = ClassIDType.LightmapSettings;
        lms.m_LightmapsMode = 1; lms.m_UseShadowmask = true;
        lms.m_LightProbes = new PPtr<LightProbes>(0, 8500, sf);
        lms.m_Lightmaps = [new LightmapData { m_Lightmap = new PPtr<Texture2D>(0, 8601, sf), m_DirLightmap = new PPtr<Texture2D>(0, 8602, sf), m_ShadowMask = new PPtr<Texture2D>(0, 8603, sf) }];
        sf.AddObject(lms);

        var filterOnly = CreateGoWithTransform(sf, ref nextId, "WaterTriggerMesh",
            new AssetStudio.Vector3(0f, 0f, 0f), new AssetStudio.Quaternion(0f, 0f, 0f, 1f),
            new AssetStudio.Vector3(1f, 1f, 1f), out var filterTransform);
        var filter = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
        filter.assetsFile = sf;
        filter.m_PathID = nextId++;
        filter.type = ClassIDType.MeshFilter;
        filter.m_GameObject = new PPtr<GameObject>(0, filterOnly.m_PathID, sf);
        filter.m_Mesh = new PPtr<Mesh>(0, cube.m_PathID, sf);
        sf.AddObject(filter);
        filterOnly.m_MeshFilter = filter;
        filterOnly.m_Components = [new PPtr<Component>(0, filterTransform.m_PathID, sf), new PPtr<Component>(0, filter.m_PathID, sf)];
        var roots = new[] { floorGo, shadowOnlyGo, sunLightGo, otherDirGo, spotGo, probeGo, filterOnly };

        // Test BOTH eager and streaming pipelines
        var eagerSnap = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "FullEnvEager");
        var streamedSnap = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
            am, descriptor: null, alreadyLoadedRoots: roots, sceneTitle: "FullEnvStreamed",
            entireScene: true, targetSubtreeGameObjectPathId: 0,
            resolveDiskPathByFileName: _ => null, shouldPreserveMaterialTextureAlpha: (_, _) => false)!;

        foreach (var snap in new[] { eagerSnap, streamedSnap })
        {
            Assert.DoesNotContain(snap.Items, i => i.GameObjectPathId == filterOnly.m_PathID);
            Assert.NotNull(snap.Environment);
            Assert.True(snap.Environment!.HasRenderSettings);
            Assert.True(snap.Environment.FogEnabled);
            Assert.Equal(8001L, snap.Environment.SkyboxMaterial.PathId);
            Assert.Equal(sunLight.m_PathID, snap.Environment.SunLight.PathId);
            Assert.Equal(8002L, snap.Environment.GeneratedSkyboxReflectionTexture.PathId);
            Assert.Equal(8500L, snap.Environment.LightProbesAsset.PathId);
            Assert.Equal(27, snap.Environment.AmbientProbeSh!.Length);
            Assert.True(snap.Environment.UseShadowmask);

            Assert.Single(snap.Lightmaps);
            Assert.Equal(8601L, snap.Lightmaps[0].ColorLightmap.PathId);
            Assert.Equal(8602L, snap.Lightmaps[0].DirLightmap.PathId);
            Assert.Equal(8603L, snap.Lightmaps[0].ShadowMask.PathId);

            Assert.Single(snap.ReflectionProbes);
            var rpInfo = snap.ReflectionProbes[0];
            Assert.Equal("CourtyardProbe", rpInfo.Name);
            Assert.Equal(new System.Numerics.Vector3(-10f, 2f, -4f), rpInfo.WorldPositionRH);
            Assert.Equal(new System.Numerics.Vector3(20f, 10f, 16f), rpInfo.BoxSize);
            Assert.Equal(new System.Numerics.Vector3(2f, 4f, -6f), rpInfo.BoxOffsetRH);
            Assert.Equal(new System.Numerics.Quaternion(0f, -1f, 0f, 0f), rpInfo.WorldToProbeRotationUnity);
            Assert.Equal(9101L, rpInfo.BakedTexture.PathId);

            // Sun light pinned FIRST despite lower intensity than BrightFillDir!
            Assert.Equal(3, snap.SceneLights.Count);
            Assert.Equal("DesignatedSun", snap.SceneLights[0].Name);
            Assert.True(snap.SceneLights[0].IsSun);
            Assert.Equal(2, snap.SceneLights[0].ShadowType);
            Assert.True(snap.SceneLights[0].UseColorTemperature);
            Assert.True(snap.SceneLights[0].EffectiveColorRgb.X > snap.SceneLights[0].EffectiveColorRgb.Z);

            // Spot light carries BOTH position AND aim direction!
            var spotInfo = snap.SceneLights.Single(l => l.Name == "HeroSpot");
            Assert.Equal(new System.Numerics.Vector3(-3f, 4f, 5f), spotInfo.DirectionOrPositionRH);
            Assert.Equal(-1f, spotInfo.DirectionRH.X, 3);
            Assert.Equal(0f, spotInfo.DirectionRH.Y, 3);
            Assert.Equal(0f, spotInfo.DirectionRH.Z, 3);
            Assert.Equal(60f, spotInfo.SpotAngle, 3);
            Assert.Equal(30f, spotInfo.InnerSpotAngle, 3);

            // Renderer lightmap/probe/shadow fields + ShadowsOnly behavior
            var floorItem = snap.Items.Single(i => i.Name == "LightmappedFloor");
            Assert.Equal(0, floorItem.LightmapIndex);
            Assert.Equal(new System.Numerics.Vector4(0.5f, 0.5f, 0.1f, 0.2f), floorItem.LightmapScaleOffset);
            Assert.Equal((byte)2, floorItem.ReflectionProbeUsage);
            Assert.Equal(7u, floorItem.RenderingLayerMask);

            var shadowOnlyItem = snap.Items.Single(i => i.Name == "RoofShadowProxy");
            Assert.Equal(Renderer.ShadowCastingModeShadowsOnly, shadowOnlyItem.CastShadows);
            Assert.True(shadowOnlyItem.IsShadowsOnly);

            var filters = new Scene3DFilterOptions(ShowRenderers: true, ShowColliders: false, ShowTriggers: false, ShowInactiveObjects: false, EnableFrustumCulling: false, VisibleLayers: null);
            Assert.True(Scene3DSceneBuilder.PassesFilter(floorItem, filters));
            Assert.False(Scene3DSceneBuilder.PassesFilter(shadowOnlyItem, filters));
            Assert.True(Scene3DSceneBuilder.PassesShadowCasterFilter(shadowOnlyItem, filters));

            // ComputeEffectiveLighting exposes MainLightInfo, AdditionalLights, Environment, UseSceneLights
            var eff = Scene3DSceneBuilder.ComputeEffectiveLighting(snap.SceneLights, useSceneLights: true, snap.Environment);
            Assert.True(eff.UsingSceneLights);
            Assert.True(eff.UseSceneLights);
            Assert.Equal("DesignatedSun", eff.MainLightInfo!.Name);
            Assert.Equal(2, eff.AdditionalLights.Count);
            Assert.Same(snap.Environment, eff.Environment);
            Assert.Equal(0.35f, eff.AmbientColor.X, 3);
            Assert.Equal(0.40f, eff.AmbientColor.Y, 3);
            Assert.Equal(0.50f, eff.AmbientColor.Z, 3);
        }

        // Strict zero AssetStudio.Object retention across all new model types
        foreach (var modelType in new[]
        {
            typeof(Scene3DEnvironmentInfo),
            typeof(Scene3DLightmapEntry),
            typeof(Scene3DReflectionProbeInfo),
            typeof(Scene3DLightInfo),
            typeof(Scene3DEffectiveLighting),
            typeof(Scene3DAssetRef)
        })
        {
            var members = modelType.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.DoesNotContain(members, m =>
                (m is FieldInfo f && typeof(AssetStudio.Object).IsAssignableFrom(f.FieldType))
                || (m is PropertyInfo p && typeof(AssetStudio.Object).IsAssignableFrom(p.PropertyType)));
        }
    }

    [Fact]
    public void SqliteScene3DLayoutCache_RoundTripsEnvironmentLightmapsReflectionProbesExtendedLightsAndRendererFields()
    {
        var sh = new float[27];
        for (int i = 0; i < 27; i++) sh[i] = (i + 1) * 0.03f;

        var original = new Scene3DPreviewSnapshot
        {
            SceneTitle = "RoundTripScene",
            UniqueMeshes =
            [
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "MeshA",
                    MeshSourceFileName = "CAB-meshes",
                    MeshPathId = 1001L,
                    LocalMin = new System.Numerics.Vector3(-1f, -1f, -1f),
                    LocalMax = new System.Numerics.Vector3(1f, 1f, 1f)
                }
            ],
            UniqueTextures =
            [
                new Scene3DTextureRef(0, "CAB-tex#100", PreserveAlpha: true, IsNormalMap: false),
                new Scene3DTextureRef(1, "CAB-tex#101", PreserveAlpha: true, IsNormalMap: true)
            ],
            Items =
            [
                new Scene3DRenderItem
                {
                    Index = 0,
                    MeshIndex = 0,
                    TextureIndex = 0,
                    NormalTextureIndex = 1,
                    Name = "BakedFloor",
                    HierarchyPath = "Root/BakedFloor",
                    IsActive = true,
                    WorldMatrix = System.Numerics.Matrix4x4.Identity,
                    WorldMin = new System.Numerics.Vector3(-1f, -1f, -1f),
                    WorldMax = new System.Numerics.Vector3(1f, 1f, 1f),
                    CastShadows = Renderer.ShadowCastingModeTwoSided,
                    ReceiveShadows = 1,
                    LightmapIndex = 2,
                    LightmapScaleOffset = new System.Numerics.Vector4(0.5f, 0.25f, 0.1f, 0.3f),
                    DynamicLightmapIndex = 1,
                    DynamicLightmapScaleOffset = new System.Numerics.Vector4(0.75f, 0.75f, 0.05f, 0.15f),
                    ReflectionProbeUsage = 2,
                    LightProbeUsage = 4,
                    RenderingLayerMask = 9u,
                    IsVertexColorMaterial = true,
                    SourceFileName = "level2",
                    GameObjectPathId = 42L
                }
            ],
            SceneLights =
            [
                new Scene3DLightInfo(
                    Name: "MainSun",
                    Kind: LightType.Directional,
                    DirectionOrPositionRH: new System.Numerics.Vector3(0f, -0.707f, 0.707f),
                    ColorRgb: new System.Numerics.Vector3(1f, 0.92f, 0.85f),
                    Intensity: 1.5f,
                    Range: 0f,
                    IsEnabled: true,
                    DirectionRH: new System.Numerics.Vector3(0f, -0.707f, 0.707f),
                    SpotAngle: 30f,
                    InnerSpotAngle: 0f,
                    ShadowType: 2,
                    ShadowStrength: 0.9f,
                    ShadowBias: 0.04f,
                    ShadowNormalBias: 0.35f,
                    ShadowNearPlane: 0.2f,
                    ShadowResolution: 3,
                    UseColorTemperature: true,
                    ColorTemperature: 5500f,
                    Lightmapping: 2,
                    BounceIntensity: 1.2f,
                    RenderingLayerMask: 5u,
                    SourceFileName: "level2",
                    LightPathId: 777L,
                    IsSun: true,
                    BakingOutputLightmapType: LightBakingOutput.Mixed,
                    MixedLightingMode: LightBakingOutput.Subtractive,
                    OcclusionMaskChannel: 2,
                    IsBaked: true),
                new Scene3DLightInfo(
                    Name: "SpotLamp",
                    Kind: LightType.Spot,
                    DirectionOrPositionRH: new System.Numerics.Vector3(-4f, 3f, 2f),
                    ColorRgb: new System.Numerics.Vector3(0.8f, 0.6f, 0.2f),
                    Intensity: 3.0f,
                    Range: 14f,
                    IsEnabled: true,
                    DirectionRH: new System.Numerics.Vector3(0f, -1f, 0f),
                    SpotAngle: 52f,
                    InnerSpotAngle: 26f,
                    ShadowType: 1,
                    SourceFileName: "level2",
                    LightPathId: 778L)
            ],
            Environment = new Scene3DEnvironmentInfo
            {
                HasRenderSettings = true,
                SkyboxMaterial = new Scene3DAssetRef("CAB-sky", 5001L, "CAB-sky#5001"),
                ShaderVectors = new Dictionary<string, System.Numerics.Vector4>
                {
                    ["_Weather"] = new(0.25f, 0.75f, 0f, 1f)
                },
                SunLight = new Scene3DAssetRef("level2", 777L, "level2#777"),
                AmbientMode = 1,
                AmbientSkyColor = new System.Numerics.Vector3(0.3f, 0.5f, 0.8f),
                AmbientEquatorColor = new System.Numerics.Vector3(0.2f, 0.3f, 0.4f),
                AmbientGroundColor = new System.Numerics.Vector3(0.1f, 0.08f, 0.05f),
                AmbientIntensity = 1.25f,
                SubtractiveShadowColor = new System.Numerics.Vector3(0.2f, 0.25f, 0.4f),
                AmbientProbeSh = sh,
                DefaultReflectionMode = 1,
                DefaultReflectionResolution = 256,
                ReflectionIntensity = 0.9f,
                ReflectionBounces = 2,
                CustomReflectionTexture = new Scene3DAssetRef("CAB-cube", 6001L, "CAB-cube#6001"),
                GeneratedSkyboxReflectionTexture = new Scene3DAssetRef("level2", 6002L, "level2#6002"),
                FogEnabled = true,
                FogMode = 1,
                FogColor = new System.Numerics.Vector3(0.55f, 0.65f, 0.75f),
                FogDensity = 0.03f,
                LinearFogStart = 12f,
                LinearFogEnd = 180f,
                LightmapsMode = 1,
                UseShadowmask = true,
                LightProbesAsset = new Scene3DAssetRef("level2", 6500L, "level2#6500")
            },
            Lightmaps =
            [
                new Scene3DLightmapEntry(
                    0,
                    new Scene3DAssetRef("CAB-lm", 7001L, "CAB-lm#7001"),
                    new Scene3DAssetRef("CAB-lm", 7002L, "CAB-lm#7002"),
                    new Scene3DAssetRef("CAB-lm", 7003L, "CAB-lm#7003"))
            ],
            ReflectionProbes =
            [
                new Scene3DReflectionProbeInfo(
                    Name: "LobbyProbe",
                    WorldPositionRH: new System.Numerics.Vector3(-2f, 3f, 5f),
                    BoxSize: new System.Numerics.Vector3(12f, 6f, 10f),
                    BoxOffsetRH: new System.Numerics.Vector3(0.5f, 1f, -0.5f),
                    Intensity: 1.3f,
                    BlendDistance: 2f,
                    BoxProjection: true,
                    Importance: 3,
                    IsHdr: true,
                    Mode: 0,
                    IsEnabled: true,
                    BakedTexture: new Scene3DAssetRef("CAB-rp", 8001L, "CAB-rp#8001"),
                    CustomBakedTexture: Scene3DAssetRef.Empty)
                {
                    WorldToProbeRotationUnity = new System.Numerics.Quaternion(0f, -1f, 0f, 0f)
                }
            ],
            BoundsMin = new System.Numerics.Vector3(-1f, -1f, -1f),
            BoundsMax = new System.Numerics.Vector3(1f, 1f, 1f),
            FocusBoundsMin = new System.Numerics.Vector3(-1f, -1f, -1f),
            FocusBoundsMax = new System.Numerics.Vector3(1f, 1f, 1f),
            RendererItemCount = 1
        };

        var blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(original, out _);
        var layout = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "path:level2");
        Assert.NotNull(layout);

        var rehydrated = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(layout!);
        var item = Assert.Single(rehydrated.Items);
        Assert.Equal(Renderer.ShadowCastingModeTwoSided, item.CastShadows);
        Assert.Equal((byte)1, item.ReceiveShadows);
        Assert.Equal(2, item.LightmapIndex);
        Assert.Equal(new System.Numerics.Vector4(0.5f, 0.25f, 0.1f, 0.3f), item.LightmapScaleOffset);
        Assert.Equal(1, item.DynamicLightmapIndex);
        Assert.Equal(new System.Numerics.Vector4(0.75f, 0.75f, 0.05f, 0.15f), item.DynamicLightmapScaleOffset);
        Assert.Equal((byte)2, item.ReflectionProbeUsage);
        Assert.Equal((byte)4, item.LightProbeUsage);
        Assert.Equal(9u, item.RenderingLayerMask);
        Assert.True(item.IsVertexColorMaterial);
        Assert.Equal(2, rehydrated.UniqueTextures.Count);
        Assert.False(rehydrated.UniqueTextures[0].IsNormalMap);
        Assert.True(rehydrated.UniqueTextures[1].IsNormalMap);

        Assert.Equal(2, rehydrated.SceneLights.Count);
        Assert.True(rehydrated.SceneLights[0].IsSun);
        Assert.Equal(LightBakingOutput.Mixed, rehydrated.SceneLights[0].BakingOutputLightmapType);
        Assert.Equal(LightBakingOutput.Subtractive, rehydrated.SceneLights[0].MixedLightingMode);
        Assert.Equal(2, rehydrated.SceneLights[0].OcclusionMaskChannel);
        Assert.True(rehydrated.SceneLights[0].IsBaked);
        Assert.True(rehydrated.SceneLights[0].IsRealtimeContributor);
        Assert.True(rehydrated.SceneLights[0].IsSubtractive);
        Assert.Equal(System.Numerics.Vector4.UnitZ, rehydrated.SceneLights[0].OcclusionProbeChannels);
        Assert.Equal(5500f, rehydrated.SceneLights[0].ColorTemperature, 4);
        Assert.Equal(777L, rehydrated.SceneLights[0].LightPathId);
        Assert.Equal(new System.Numerics.Vector3(0f, -1f, 0f), rehydrated.SceneLights[1].DirectionRH);
        Assert.Equal(52f, rehydrated.SceneLights[1].SpotAngle, 4);
        Assert.Equal(26f, rehydrated.SceneLights[1].InnerSpotAngle, 4);

        Assert.NotNull(rehydrated.Environment);
        Assert.Equal("CAB-sky", rehydrated.Environment!.SkyboxMaterial.SourceFileName);
        Assert.Equal(new System.Numerics.Vector4(0.25f, 0.75f, 0f, 1f), rehydrated.Environment.ShaderVectors["_Weather"]);
        Assert.Equal(5001L, rehydrated.Environment.SkyboxMaterial.PathId);
        Assert.Equal(6001L, rehydrated.Environment.CustomReflectionTexture.PathId);
        Assert.Equal(6002L, rehydrated.Environment.GeneratedSkyboxReflectionTexture.PathId);
        Assert.Equal(6500L, rehydrated.Environment.LightProbesAsset.PathId);
        Assert.Equal(27, rehydrated.Environment.AmbientProbeSh!.Length);
        Assert.Equal(sh[26], rehydrated.Environment.AmbientProbeSh[26], 5);
        Assert.True(rehydrated.Environment.FogEnabled);
        Assert.Equal(180f, rehydrated.Environment.LinearFogEnd, 4);
        Assert.True(rehydrated.Environment.UseShadowmask);

        var lm = Assert.Single(rehydrated.Lightmaps);
        Assert.Equal(7001L, lm.ColorLightmap.PathId);
        Assert.Equal(7002L, lm.DirLightmap.PathId);
        Assert.Equal(7003L, lm.ShadowMask.PathId);

        var probe = Assert.Single(rehydrated.ReflectionProbes);
        Assert.Equal("LobbyProbe", probe.Name);
        Assert.Equal(new System.Numerics.Vector3(-2f, 3f, 5f), probe.WorldPositionRH);
        Assert.Equal(8001L, probe.BakedTexture.PathId);
        Assert.Equal(original.ReflectionProbes[0].WorldToProbeRotationUnity, probe.WorldToProbeRotationUnity);
        Assert.True(probe.BoxProjection);
    }

    [Fact]
    public void Scene3DMeshGeometryBuilder_OffsetsSubMeshBaseVertex_ForBothSingleSliceAndFullMesh()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-basevertex");

        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = sf.version;
        mesh.m_PathID = 5001L;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = "MultiSubMeshWithBaseVertex";
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);

        // 6 vertices: [0..2] belong to submesh 0, [3..5] belong to submesh 1 (baseVertex = 3)
        mesh.m_VertexCount = 6;
        mesh.m_Vertices =
        [
            0f, 0f, 0f,   1f, 0f, 0f,   0f, 1f, 0f,
            10f, 0f, 0f, 11f, 0f, 0f, 10f, 1f, 0f
        ];
        mesh.m_Normals =
        [
            0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f,
            0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f
        ];
        mesh.m_UV0 = [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f];
        // Both submeshes use local indices [0, 1, 2]; submesh 1 relies on baseVertex = 3.
        mesh.m_Indices = [0u, 1u, 2u, 0u, 1u, 2u];
        mesh.m_SubMeshes =
        [
            new SubMesh { firstByte = 0, indexCount = 3, baseVertex = 0, firstVertex = 0, vertexCount = 3, topology = GfxPrimitiveType.Triangles },
            new SubMesh { firstByte = 6, indexCount = 3, baseVertex = 3, firstVertex = 3, vertexCount = 3, topology = GfxPrimitiveType.Triangles }
        ];

        // 1) All submeshes (subMeshCount == 0) must still iterate m_SubMeshes and apply baseVertex = 3 to submesh 1!
        var fullPayload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, firstSubMesh: 0, subMeshCount: 0);
        Assert.True(fullPayload.IsValid);
        Assert.Equal(6, fullPayload.Indices.Length);
        // Winding reversed for RH: (0,2,1) and (3,5,4)
        Assert.Equal([0, 2, 1, 3, 5, 4], fullPayload.Indices);

        // 2) Single submesh slice (firstSubMesh = 1, subMeshCount = 1) must reference vertices 3..5 (X = -10/-11 in RH)!
        var slicePayload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, firstSubMesh: 1, subMeshCount: 1);
        Assert.True(slicePayload.IsValid);
        Assert.Equal(3, slicePayload.Indices.Length);
        foreach (int idx in slicePayload.Indices)
        {
            float rhX = slicePayload.InterleavedPosNormUv[idx * Scene3DMeshGeometryBuilder.VertexFloatStride];
            Assert.True(rhX <= -9.5f, $"Expected submesh 1 vertex in X <= -9.5 (from baseVertex=3), got {rhX}");
        }

        // 3) Scene3DOccluderMesh.FromUnityMesh must also apply SubMesh.baseVertex!
        var occSlice = Scene3DOccluderMesh.FromUnityMesh(mesh, firstSubMesh: 1, subMeshCount: 1);
        Assert.True(occSlice.IsValid);
        Assert.Equal(3, occSlice.VertexCount);
        Assert.All(Enumerable.Range(0, occSlice.VertexCount), v => Assert.True(occSlice.Positions[v * 3] <= -9.5f));
    }

    [Fact]
    public void Scene3DMeshGeometryBuilder_PreservesFoliageCustomCanopyNormalWinding_AndFiltersNonFiniteUv0()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-foliage");

        // 1) Foliage card mesh: 6 cards whose geometric normals point -Y while custom outward canopy
        // normals point upward/outward (100% disagree with geometric normals — previously corrupted!).
        var foliageMesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        foliageMesh.assetsFile = sf;
        foliageMesh.version = sf.version;
        foliageMesh.m_PathID = 5101L;
        foliageMesh.type = ClassIDType.Mesh;
        foliageMesh.m_Name = "CanopyLeafCards";
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(foliageMesh, true);

        var verts = new List<float>();
        var norms = new List<float>();
        var uvs = new List<float>();
        var indices = new List<uint>();
        for (int c = 0; c < 6; c++)
        {
            uint b = (uint)(verts.Count / 3);
            float ox = c * 1.5f;
            // Card in XZ plane; in Unity LH (0,1,2) has RH reversed winding (0,2,1) whose face normal is (0, -1, 0)
            verts.AddRange([ox, 0f, 0f, ox + 1f, 0f, 0f, ox + 1f, 0f, 1f, ox, 0f, 1f]);
            // Custom spherical canopy outward normal pointing strongly +Y (disagrees with geometric normal!)
            norms.AddRange([0.1f, 0.99f, 0.1f, 0.1f, 0.99f, 0.1f, 0.1f, 0.99f, 0.1f, 0.1f, 0.99f, 0.1f]);
            uvs.AddRange([0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f]);
            indices.AddRange([b + 0, b + 1, b + 2, b + 0, b + 2, b + 3]);
        }

        foliageMesh.m_VertexCount = verts.Count / 3;
        foliageMesh.m_Vertices = verts.ToArray();
        foliageMesh.m_Normals = norms.ToArray();
        foliageMesh.m_UV0 = uvs.ToArray();
        foliageMesh.m_Indices = indices;
        foliageMesh.m_SubMeshes =
        [
            new SubMesh { firstByte = 0, indexCount = (uint)indices.Count, topology = GfxPrimitiveType.Triangles }
        ];

        var builtFoliage = Scene3DMeshGeometryBuilder.BuildFromMesh(foliageMesh);
        Assert.True(builtFoliage.IsValid);
        Assert.Equal(indices.Count, builtFoliage.Indices.Length);
        // Must keep Unity's RH-converted winding (0, 2, 1), NOT flipped back to (0, 1, 2)!
        Assert.Equal(0, builtFoliage.Indices[0]);
        Assert.Equal(2, builtFoliage.Indices[1]);
        Assert.Equal(1, builtFoliage.Indices[2]);

        // 2) Mesh.Uv0Stride / HasFiniteUv0 + non-finite UV0 triangle filtering
        Assert.Equal(2, foliageMesh.Uv0Stride);
        Assert.True(foliageMesh.HasFiniteUv0(0, 2));
        foliageMesh.m_UV0[0] = float.NaN;
        Assert.False(foliageMesh.HasFiniteUv0(0, 2));

        var filtered = Scene3DMeshGeometryBuilder.BuildFromMesh(foliageMesh);
        Assert.True(filtered.IsValid);
        // The 2 triangles touching vertex 0 (NaN UV) are filtered out, leaving 10 valid triangles (30 indices)
        Assert.Equal((12 - 2) * 3, filtered.Indices.Length);
        Assert.DoesNotContain(0, filtered.Indices);
    }

    [Fact]
    public void GLTextureSettings_BinaryAndTypeTree_PreservesWrapUWrapVAndWrapWAcrossUnityVersions()
    {
        using var am = new AssetsManager();

        // 1) Binary Unity 2022.3 (separate WrapU=1, WrapV=2, WrapW=3)
        var sf2022 = CreateSyntheticSerializedFile(am, "tex_2022.assets", version: [2022, 3, 10, 1]);
        byte[] bytes2022;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(2);     // m_FilterMode = Trilinear
            bw.Write(8);     // m_Aniso
            bw.Write(-0.5f); // m_MipBias
            bw.Write(1);     // m_WrapU = Clamp
            bw.Write(2);     // m_WrapV = Mirror
            bw.Write(3);     // m_WrapW = MirrorOnce
            bytes2022 = ms.ToArray();
        }
        var settings2022 = new GLTextureSettings(CreateObjectReader(sf2022, ClassIDType.Texture2D, 1, bytes2022));
        Assert.Equal(1, settings2022.m_WrapMode);
        Assert.Equal(2, settings2022.m_WrapV);
        Assert.Equal(3, settings2022.m_WrapW);

        // 2) Binary Unity 5.6 (< 2017.1: single m_WrapMode=1 defaults m_WrapV and m_WrapW to 1)
        var sf56 = CreateSyntheticSerializedFile(am, "tex_56.assets", version: [5, 6, 7, 1]);
        byte[] bytes56;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(1);  // m_FilterMode
            bw.Write(4);  // m_Aniso
            bw.Write(0f); // m_MipBias
            bw.Write(1);  // m_WrapMode = Clamp
            bytes56 = ms.ToArray();
        }
        var settings56 = new GLTextureSettings(CreateObjectReader(sf56, ClassIDType.Texture2D, 2, bytes56));
        Assert.Equal(1, settings56.m_WrapMode);
        Assert.Equal(1, settings56.m_WrapV);
        Assert.Equal(1, settings56.m_WrapW);

        // 3) TypeTree Texture2D with distinct m_WrapU/m_WrapV/m_WrapW
        var tt = new TypeTree
        {
            m_Nodes =
            [
                Node(0, "Texture2D", "Base"),
                Node(1, "string", "m_Name", 0x4000),
                Node(1, "int", "m_Width"),
                Node(1, "int", "m_Height"),
                Node(1, "int", "m_TextureFormat"),
                Node(1, "GLTextureSettings", "m_TextureSettings"),
                Node(2, "int", "m_FilterMode"),
                Node(2, "int", "m_Aniso"),
                Node(2, "float", "m_MipBias"),
                Node(2, "int", "m_WrapU"),
                Node(2, "int", "m_WrapV"),
                Node(2, "int", "m_WrapW"),
                Node(1, "TypelessData", "image data"),
                Node(2, "int", "size"),
                Node(2, "UInt8", "data")
            ]
        };
        byte[] ttPayload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            WriteAlignedString(bw, "WrapTestTex");
            bw.Write(1); // m_Width
            bw.Write(1); // m_Height
            bw.Write((int)TextureFormat.RGBA32);
            bw.Write(1);  // m_FilterMode
            bw.Write(2);  // m_Aniso
            bw.Write(0f); // m_MipBias
            bw.Write(0);  // m_WrapU = Repeat
            bw.Write(1);  // m_WrapV = Clamp
            bw.Write(2);  // m_WrapW = Mirror
            bw.Write(4);  // image data size
            bw.Write([255, 128, 64, 255]);
            ttPayload = ms.ToArray();
        }
        var tex = new Texture2D(CreateObjectReader(sf2022, ClassIDType.Texture2D, 3, ttPayload, tt));
        Assert.Equal("WrapTestTex", tex.m_Name);
        Assert.Equal(0, tex.m_TextureSettings.m_WrapMode);
        Assert.Equal(1, tex.m_TextureSettings.m_WrapV);
        Assert.Equal(2, tex.m_TextureSettings.m_WrapW);
    }

    [Fact]
    public void Texture3D_BinaryTypeTreeAndAssetsManagerRegistration_DeserializesVolumeMetadataAndData()
    {
        using var am = new AssetsManager();
        var sf2022 = CreateSyntheticSerializedFile(am, "vol_2022.assets", version: [2022, 3, 20, 1]);

        // 1) Binary 2022.3 Texture3D created through AssetsManager.CreateObjectFromReader
        byte[] voxels = [10, 20, 30, 255, 40, 50, 60, 255, 70, 80, 90, 255, 100, 110, 120, 255];
        byte[] binary2022;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            WriteAlignedString(bw, "ColorGradingLut3D");
            // Texture base (2022.3): m_ForcedFallbackFormat, m_DownscaleFallback, m_IsAlphaChannelOptional, align
            bw.Write(4);
            bw.Write(false);
            bw.Write(false);
            WriteAligned(bw);
            // Texture3D 2019.1+ header
            bw.Write(0);      // m_ColorSpace = Linear
            bw.Write(8);      // m_Format = GraphicsFormat.R8G8B8A8_UNorm -> RGBA32
            bw.Write(2);      // m_Width
            bw.Write(1);      // m_Height
            bw.Write(2);      // m_Depth
            bw.Write(1);      // m_MipCount
            bw.Write((uint)voxels.Length); // m_DataSize
            // GLTextureSettings (2017+)
            bw.Write(1);      // m_FilterMode = Bilinear
            bw.Write(1);      // m_Aniso
            bw.Write(0f);     // m_MipBias
            bw.Write(1);      // m_WrapU = Clamp
            bw.Write(1);      // m_WrapV = Clamp
            bw.Write(1);      // m_WrapW = Clamp
            bw.Write(0);      // m_UsageMode (2020.2+)
            bw.Write(true);   // m_IsReadable
            WriteAligned(bw);
            bw.Write(voxels.Length);
            bw.Write(voxels);
            WriteAligned(bw);
            // Empty m_StreamData (2020+: Int64 offset, UInt32 size, string path)
            bw.Write(0L);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);
            binary2022 = ms.ToArray();
        }

        var objReader = CreateObjectReader(sf2022, ClassIDType.Texture3D, 701, binary2022);
        sf2022.reader = new FileReader("vol_2022.assets", new MemoryStream(binary2022));
        var obj = AssetsManager.CreateObjectFromReader(objReader);
        var tex3d = Assert.IsType<Texture3D>(obj);
        Assert.False(tex3d.IsTruncated);
        Assert.True(tex3d.IsFormatSupported);
        Assert.Equal("ColorGradingLut3D", tex3d.m_Name);
        Assert.Equal(0, tex3d.m_ColorSpace);
        Assert.Equal(TextureFormat.RGBA32, tex3d.m_TextureFormat);
        Assert.Equal(2, tex3d.m_Width);
        Assert.Equal(1, tex3d.m_Height);
        Assert.Equal(2, tex3d.m_Depth);
        Assert.Equal(1, tex3d.m_MipCount);
        Assert.Equal((uint)voxels.Length, tex3d.m_DataSize);
        Assert.Equal(voxels.Length, tex3d.m_CompleteImageSize);
        Assert.True(tex3d.m_IsReadable);
        Assert.Equal(1, tex3d.m_TextureSettings.m_WrapMode);
        Assert.Equal(1, tex3d.m_TextureSettings.m_WrapV);
        Assert.Equal(1, tex3d.m_TextureSettings.m_WrapW);
        Assert.Equal(voxels, tex3d.image_data.GetData());

        // 2) TypeTree Texture3D with external m_StreamData
        var tt = new TypeTree
        {
            m_Nodes =
            [
                Node(0, "Texture3D", "Base"),
                Node(1, "string", "m_Name", 0x4000),
                Node(1, "int", "m_ColorSpace"),
                Node(1, "int", "m_Format"),
                Node(1, "int", "m_Width"),
                Node(1, "int", "m_Height"),
                Node(1, "int", "m_Depth"),
                Node(1, "int", "m_MipCount"),
                Node(1, "unsigned int", "m_CompleteImageSize"),
                Node(1, "GLTextureSettings", "m_TextureSettings"),
                Node(2, "int", "m_FilterMode"),
                Node(2, "int", "m_Aniso"),
                Node(2, "float", "m_MipBias"),
                Node(2, "int", "m_WrapU"),
                Node(2, "int", "m_WrapV"),
                Node(2, "int", "m_WrapW"),
                Node(1, "bool", "m_IsReadable", 0x4000),
                Node(1, "TypelessData", "image data"),
                Node(2, "int", "size"),
                Node(2, "UInt8", "data"),
                Node(1, "StreamingInfo", "m_StreamData"),
                Node(2, "UInt64", "offset"),
                Node(2, "unsigned int", "size"),
                Node(2, "string", "path", 0x4000)
            ]
        };
        byte[] ttBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            WriteAlignedString(bw, "StreamedFogVolume");
            bw.Write(1);   // m_ColorSpace = sRGB
            bw.Write(48);  // GraphicsFormat.R16G16B16A16_SFloat -> RGBAHalf
            bw.Write(16);  // m_Width
            bw.Write(16);  // m_Height
            bw.Write(8);   // m_Depth
            bw.Write(3);   // m_MipCount
            bw.Write(65536u);
            bw.Write(1); bw.Write(1); bw.Write(0f); bw.Write(0); bw.Write(1); bw.Write(2);
            bw.Write(false); WriteAligned(bw);
            bw.Write(0);   // inline image data size = 0
            bw.Write(1024L);
            bw.Write(65536u);
            WriteAlignedString(bw, "archive:/CAB-vol/CAB-vol.resS");
            ttBytes = ms.ToArray();
        }

        var streamed3d = new Texture3D(CreateObjectReader(sf2022, ClassIDType.Texture3D, 702, ttBytes, tt));
        Assert.Equal("StreamedFogVolume", streamed3d.m_Name);
        Assert.Equal(TextureFormat.RGBAHalf, streamed3d.m_TextureFormat);
        Assert.Equal(16, streamed3d.m_Width);
        Assert.Equal(16, streamed3d.m_Height);
        Assert.Equal(8, streamed3d.m_Depth);
        Assert.Equal(3, streamed3d.m_MipCount);
        Assert.Equal(65536, streamed3d.m_CompleteImageSize);
        Assert.Equal(0, streamed3d.m_TextureSettings.m_WrapMode);
        Assert.Equal(1, streamed3d.m_TextureSettings.m_WrapV);
        Assert.Equal(2, streamed3d.m_TextureSettings.m_WrapW);
        Assert.NotNull(streamed3d.m_StreamData);
        Assert.Equal(1024L, streamed3d.m_StreamData!.offset);
        Assert.Equal(65536u, streamed3d.m_StreamData.size);
        Assert.Equal("archive:/CAB-vol/CAB-vol.resS", streamed3d.m_StreamData.path);
    }

    [Fact]
    public void Renderer_GetMaterialSlotForSubMesh_ResolvesStaticBatchSubsetIndicesAndUnbatchedSlots()
    {
        var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));

        // 1) Unbatched: direct 1:1 subMesh -> slot
        Assert.Equal(0, mr.GetMaterialSlotForSubMesh(0));
        Assert.Equal(3, mr.GetMaterialSlotForSubMesh(3));
        Assert.Equal(-1, mr.GetMaterialSlotForSubMesh(-1));

        // 2) Legacy m_SubsetIndices (non-contiguous reordered submesh indices -> Array.IndexOf slot!)
        mr.m_SubsetIndices = [5u, 2u, 9u];
        Assert.Equal(0, mr.GetMaterialSlotForSubMesh(5));
        Assert.Equal(1, mr.GetMaterialSlotForSubMesh(2));
        Assert.Equal(2, mr.GetMaterialSlotForSubMesh(9));
        Assert.Equal(-1, mr.GetMaterialSlotForSubMesh(0));
        Assert.Equal(-1, mr.GetMaterialSlotForSubMesh(4));

        // 3) Modern m_StaticBatchInfo (firstSubMesh=4, subMeshCount=2)
        mr.m_SubsetIndices = null;
        mr.m_StaticBatchInfo = (StaticBatchInfo)RuntimeHelpers.GetUninitializedObject(typeof(StaticBatchInfo));
        mr.m_StaticBatchInfo.firstSubMesh = 4;
        mr.m_StaticBatchInfo.subMeshCount = 2;
        Assert.Equal(-1, mr.GetMaterialSlotForSubMesh(3));
        Assert.Equal(0, mr.GetMaterialSlotForSubMesh(4));
        Assert.Equal(1, mr.GetMaterialSlotForSubMesh(5));
        Assert.Equal(-1, mr.GetMaterialSlotForSubMesh(6));
    }

    [Fact]
    public void MaterialVariant_ChildUvScaleOffsetAndParentTexture_MergeCleanlyInPbrEagerAndStreamingPipelines()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-variants");
        long nextId = 8000;

        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.assetsFile = sf; tex.m_PathID = nextId++; tex.type = ClassIDType.Texture2D;
        tex.m_Name = "BrickWall_Albedo"; tex.m_Width = 64; tex.m_Height = 64;
        sf.AddObject(tex);

        var parentMat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        parentMat.assetsFile = sf; parentMat.m_PathID = nextId++; parentMat.type = ClassIDType.Material;
        parentMat.m_Name = "BrickWall_Base";
        parentMat.m_CustomRenderQueue = 2000;
        parentMat.m_ValidKeywords = Array.Empty<string>();
        parentMat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        parentMat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs =
            [
                new KeyValuePair<string, UnityTexEnv>(
                    "_BaseMap",
                    new UnityTexEnv(new PPtr<Texture>(0, tex.m_PathID, sf), new AssetStudio.Vector2(1f, 1f), new AssetStudio.Vector2(0f, 0f)))
            ],
            m_Floats = Array.Empty<KeyValuePair<string, float>>(),
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Colors = [new KeyValuePair<string, Color>("_BaseColor", new Color(1f, 1f, 1f, 1f))]
        };
        sf.AddObject(parentMat);

        // Child Material Variant overrides _BaseMap tiling/offset to (4, 6) / (0.25, 0.5) while inheriting texture (PPtr(0,0))!
        var childMat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        childMat.assetsFile = sf; childMat.m_PathID = nextId++; childMat.type = ClassIDType.Material;
        childMat.m_Name = "BrickWall_TiledVariant";
        childMat.m_Parent = new PPtr<Material>(0, parentMat.m_PathID, sf);
        childMat.m_CustomRenderQueue = -1;
        childMat.m_ValidKeywords = Array.Empty<string>();
        childMat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        childMat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs =
            [
                new KeyValuePair<string, UnityTexEnv>(
                    "_BaseMap",
                    new UnityTexEnv(new PPtr<Texture>(0, 0, sf), new AssetStudio.Vector2(4f, 6f), new AssetStudio.Vector2(0.25f, 0.5f)))
            ],
            m_Floats = Array.Empty<KeyValuePair<string, float>>(),
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Colors = Array.Empty<KeyValuePair<string, Color>>()
        };
        sf.AddObject(childMat);

        // 1) MaterialPbrApproximationResolver preserves child ST + parent texture!
        var pbr = MaterialPbrApproximationResolver.Resolve(childMat, "Universal Render Pipeline/Lit");
        Assert.NotNull(pbr.BaseColorSlot);
        Assert.Equal("_BaseMap", pbr.BaseColorSlot!.PropertyName);
        Assert.Equal("BrickWall_Albedo", pbr.BaseColorSlot.TextureName);
        Assert.Equal(4f, pbr.BaseColorScale.X, 4);
        Assert.Equal(6f, pbr.BaseColorScale.Y, 4);
        Assert.Equal(0.25f, pbr.BaseColorOffset.X, 4);
        Assert.Equal(0.5f, pbr.BaseColorOffset.Y, 4);

        // 2) Eager Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial preserves child ST + parent texture!
        var eagerSurface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(childMat, "Universal Render Pipeline/Lit");
        Assert.Same(tex, eagerSurface.DirectTexture);
        Assert.Equal(new System.Numerics.Vector4(4f, 6f, 0.25f, 0.5f), eagerSurface.UvScaleOffset);

        // 3) Streaming Scene3DStreamingSceneAssembler merges child ST + parent texture!
        var cube = CreateUnitCubeMesh(sf, nextId++, "VariantWallMesh");
        var wallGo = CreateRenderedGo(sf, ref nextId, "VariantWall", cube, new AssetStudio.Vector3(0f, 0f, 0f), out var wallMr);
        wallMr.m_Materials = [new PPtr<Material>(0, childMat.m_PathID, sf)];

        var streamedSnap = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
            am, descriptor: null, alreadyLoadedRoots: [wallGo], sceneTitle: "VariantScene",
            entireScene: true, targetSubtreeGameObjectPathId: 0,
            resolveDiskPathByFileName: _ => null, shouldPreserveMaterialTextureAlpha: (_, _) => false)!;
        var wallItem = Assert.Single(streamedSnap.Items);
        Assert.True(wallItem.TextureIndex >= 0);
        Assert.StartsWith("CAB-variants#", streamedSnap.UniqueTextures[wallItem.TextureIndex].AssetUniqueId, StringComparison.Ordinal);
        Assert.EndsWith($"#{tex.m_PathID}", streamedSnap.UniqueTextures[wallItem.TextureIndex].AssetUniqueId, StringComparison.Ordinal);
        Assert.Equal(new System.Numerics.Vector4(4f, 6f, 0.25f, 0.5f), wallItem.UvScaleOffset);
    }

    [Fact]
    public void FoliageHeuristics_DetectsLeafSlotsClipThresholdAndTreeShadersAsCutoutDoubleSided()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-foliage-mat");
        var leafTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        leafTex.assetsFile = sf; leafTex.m_PathID = 9501L; leafTex.type = ClassIDType.Texture2D;
        leafTex.m_Name = "Oak_Leaves_Albedo";
        sf.AddObject(leafTex);

        // 1) _LeafTex slot + _ClipThreshold -> Mask + DoubleSided + PreserveAlpha
        var leafMat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        leafMat.assetsFile = sf; leafMat.m_PathID = 9502L; leafMat.type = ClassIDType.Material;
        leafMat.m_Name = "Canopy_Mat";
        leafMat.m_CustomRenderQueue = 2000;
        leafMat.m_ValidKeywords = Array.Empty<string>();
        leafMat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        leafMat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs =
            [
                new KeyValuePair<string, UnityTexEnv>(
                    "_LeafTex",
                    new UnityTexEnv(new PPtr<Texture>(0, leafTex.m_PathID, sf), new AssetStudio.Vector2(1f, 1f), new AssetStudio.Vector2(0f, 0f)))
            ],
            m_Floats = [new KeyValuePair<string, float>("_ClipThreshold", 0.35f)],
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Colors = Array.Empty<KeyValuePair<string, Color>>()
        };
        sf.AddObject(leafMat);

        var leafSurface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(leafMat, "Shader Graphs/CustomSurface");
        Assert.Same(leafTex, leafSurface.DirectTexture);
        Assert.Equal((int)MaterialPbrAlphaMode.Mask, leafSurface.AlphaMode);
        Assert.Equal(0.35f, leafSurface.AlphaCutoff, 3);
        Assert.True(leafSurface.IsDoubleSided);
        Assert.True(leafSurface.PreserveAlpha);
        Assert.False(leafSurface.IsVertexColorMaterial);

        // 2) Vegetation / Tree shader name with _Cutoff -> Mask + DoubleSided
        var vegMat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        vegMat.assetsFile = sf; vegMat.m_PathID = 9503L; vegMat.type = ClassIDType.Material;
        vegMat.m_Name = "ForestGround_Mat";
        vegMat.m_CustomRenderQueue = 2000;
        vegMat.m_ValidKeywords = Array.Empty<string>();
        vegMat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        vegMat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = Array.Empty<KeyValuePair<string, UnityTexEnv>>(),
            m_Floats = [new KeyValuePair<string, float>("_Cutoff", 0.4f)],
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Colors = Array.Empty<KeyValuePair<string, Color>>()
        };
        sf.AddObject(vegMat);

        var vegSurface = Scene3DSceneBuilder.BuildResolvedSurfaceFromMaterial(vegMat, "Shader Graphs/VegetationFoliage");
        Assert.Equal((int)MaterialPbrAlphaMode.Mask, vegSurface.AlphaMode);
        Assert.True(vegSurface.IsDoubleSided);
        Assert.True(vegSurface.PreserveAlpha);
    }

    private static GameObject CreateGoWithTransform(
        SerializedFile sf,
        ref long nextPathId,
        string name,
        AssetStudio.Vector3 localPos,
        AssetStudio.Quaternion localRot,
        AssetStudio.Vector3 localScale,
        out Transform tr)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf; go.m_PathID = nextPathId++; go.type = ClassIDType.GameObject;
        go.m_Name = name; go.m_IsActive = true; go.m_Layer = 0;
        sf.AddObject(go);

        tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf; tr.m_PathID = nextPathId++; tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalPosition = localPos; tr.m_LocalRotation = localRot; tr.m_LocalScale = localScale;
        tr.m_Father = new PPtr<Transform>(0, 0, sf); tr.m_Children = Array.Empty<PPtr<Transform>>();
        sf.AddObject(tr);

        go.m_Transform = tr;
        go.m_Components = [new PPtr<Component>(0, tr.m_PathID, sf)];
        return go;
    }

    private static GameObject CreateRenderedGo(
        SerializedFile sf,
        ref long nextPathId,
        string name,
        Mesh mesh,
        AssetStudio.Vector3 localPos,
        out MeshRenderer mr)
    {
        var go = CreateGoWithTransform(sf, ref nextPathId, name, localPos, new AssetStudio.Quaternion(0f, 0f, 0f, 1f), new AssetStudio.Vector3(1f, 1f, 1f), out var tr);

        var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
        mf.assetsFile = sf; mf.m_PathID = nextPathId++; mf.type = ClassIDType.MeshFilter;
        mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        sf.AddObject(mf);

        mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        mr.assetsFile = sf; mr.m_PathID = nextPathId++; mr.type = ClassIDType.MeshRenderer;
        mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mr.m_Enabled = true; mr.m_CastShadows = Renderer.ShadowCastingModeOn; mr.m_ReceiveShadows = 1;
        mr.m_LightmapIndex = 0xFFFF; mr.m_LightmapIndexDynamic = 0xFFFF;
        mr.m_LightmapTilingOffset = new AssetStudio.Vector4(1f, 1f, 0f, 0f);
        mr.m_LightmapTilingOffsetDynamic = new AssetStudio.Vector4(1f, 1f, 0f, 0f);
        mr.m_ReflectionProbeUsage = 1; mr.m_LightProbeUsage = 1; mr.m_RenderingLayerMask = 1;
        mr.m_Materials = Array.Empty<PPtr<Material>>();
        sf.AddObject(mr);

        go.m_MeshFilter = mf;
        go.m_MeshRenderer = mr;
        go.m_Components =
        [
            new PPtr<Component>(0, tr.m_PathID, sf),
            new PPtr<Component>(0, mf.m_PathID, sf),
            new PPtr<Component>(0, mr.m_PathID, sf)
        ];
        return go;
    }
}
