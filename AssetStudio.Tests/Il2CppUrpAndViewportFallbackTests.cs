#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Avalonia;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class Il2CppUrpAndViewportFallbackTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void TryReadStrippedUniversalPipeline_DecodesUrp14RendererListDefaultIndexAndFlags()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets");
        var asset = CreateStrippedUrp14PipelineAsset(
            file,
            pathId: 9532L,
            name: "UniversalRP-HighQuality",
            renderers: [(0, 9529L), (0, 9531L)],
            defaultRendererIndex: 1,
            requireDepthTexture: true,
            requireOpaqueTexture: false,
            supportsHdr: true,
            colorGradingMode: 1);

        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(asset, out var decoded));
        Assert.Equal(2, decoded.Renderers.Length);
        Assert.Equal(0, decoded.Renderers[0].m_FileID);
        Assert.Equal(9529L, decoded.Renderers[0].m_PathID);
        Assert.Equal(0, decoded.Renderers[1].m_FileID);
        Assert.Equal(9531L, decoded.Renderers[1].m_PathID);
        Assert.Equal(1, decoded.DefaultRendererIndex);
        Assert.True(decoded.RequireDepthTexture);
        Assert.False(decoded.RequireOpaqueTexture);
        Assert.True(decoded.SupportsHdr);
        Assert.Equal(1, decoded.ColorGradingMode);
    }

    [Fact]
    public void TryReadStrippedUniversalPipeline_RejectsUnknownHashAndInvalidMatchingLayout()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets");

        var unknownHashAsset = CreateStrippedUrp14PipelineAsset(
            file,
            pathId: 100L,
            name: "UniversalRP-OtherVersion",
            renderers: [(0, 200L)],
            defaultRendererIndex: 0,
            requireDepthTexture: true,
            requireOpaqueTexture: true,
            supportsHdr: false,
            colorGradingMode: 0,
            oldTypeHashHex: "1B65D134515F77361A13E2B20F6EA761");
        Assert.False(PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(unknownHashAsset, out _));

        var outOfRangeIndexAsset = CreateStrippedUrp14PipelineAsset(
            file,
            pathId: 101L,
            name: "UniversalRP-BadIndex",
            renderers: [(0, 200L)],
            defaultRendererIndex: 3,
            requireDepthTexture: false,
            requireOpaqueTexture: false,
            supportsHdr: false,
            colorGradingMode: 0);
        Assert.Throws<InvalidDataException>(() => PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(outOfRangeIndexAsset, out _));

        var truncatedAsset = CreateStrippedUrp14PipelineAsset(
            file,
            pathId: 102L,
            name: "UniversalRP-Truncated",
            renderers: [(0, 200L)],
            defaultRendererIndex: 0,
            requireDepthTexture: false,
            requireOpaqueTexture: false,
            supportsHdr: false,
            colorGradingMode: 0,
            truncateBytes: 16);
        Assert.Throws<InvalidDataException>(() => PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(truncatedAsset, out _));
    }

    [Theory]
    [InlineData("UniversalRendererData", PlayerRenderPipelineSettings.UniversalRenderer)]
    [InlineData("Renderer2DData", PlayerRenderPipelineSettings.Renderer2D)]
    public void SceneCameraReader_ResolvesStrippedUrp14PipelineWithoutTypeTreesOrManagedAssemblies(
        string rendererClassName,
        string expectedDefaultRenderer)
    {
        using var manager = new AssetsManager();
        var gga = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets");
        var ggm = CreateSyntheticSerializedFile(manager, "globalgamemanagers");
        ggm.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });
        var scene = CreateSyntheticSerializedFile(manager, "CAB-stage-scene");
        scene.m_Types = [new SerializedType { classID = (int)ClassIDType.GameObject }];

        var pipelineScript = AddMonoScript(gga, 7162L, PlayerRenderPipelineSettings.UniversalNamespace, "UniversalRenderPipelineAsset");
        var rendererScript = AddMonoScript(gga, 7163L, PlayerRenderPipelineSettings.UniversalNamespace, rendererClassName);
        var rendererAsset = AddSimpleStrippedMonoBehaviour(gga, 9529L, rendererScript.m_PathID, "ActiveRenderer");
        var pipelineAsset = CreateStrippedUrp14PipelineAsset(
            gga,
            pathId: 9532L,
            name: "UniversalRP-HighQuality",
            renderers: [(0, rendererAsset.m_PathID)],
            defaultRendererIndex: 0,
            requireDepthTexture: true,
            requireOpaqueTexture: true,
            supportsHdr: true,
            colorGradingMode: 0,
            scriptPathId: pipelineScript.m_PathID);

        PopulateStripped2022PlayerSettings(ggm, pipelineFileId: 1, pipelinePathId: pipelineAsset.m_PathID);

        var result = SceneCameraReader.Read([scene], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(result.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Universal, result.ActiveRenderPipeline);
        Assert.Equal(expectedDefaultRenderer, result.DefaultRenderer);
        Assert.NotNull(result.Volumes);
    }

    [Fact]
    public void SceneCameraReader_FallsBackGracefullyForUnrecognizedStrippedUrpPipelineAndStrippedCameraData()
    {
        using var manager = new AssetsManager();
        var gga = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets");
        var ggm = CreateSyntheticSerializedFile(manager, "globalgamemanagers");
        ggm.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });

        var scene = CreateSyntheticSerializedFile(manager, "level3");
        scene.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });
        scene.m_Types =
        [
            new SerializedType { classID = (int)ClassIDType.GameObject },
            new SerializedType { classID = (int)ClassIDType.Camera }
        ];

        var pipelineScript = AddMonoScript(gga, 7162L, PlayerRenderPipelineSettings.UniversalNamespace, "UniversalRenderPipelineAsset");
        var cameraDataScript = AddMonoScript(gga, 7164L, PlayerRenderPipelineSettings.UniversalNamespace, "UniversalAdditionalCameraData");
        var pipelineAsset = CreateStrippedUrp14PipelineAsset(
            gga,
            pathId: 9532L,
            name: "UniversalRP-StrippedOtherVersion",
            renderers: [(0, 9999L)],
            defaultRendererIndex: 0,
            requireDepthTexture: true,
            requireOpaqueTexture: true,
            supportsHdr: true,
            colorGradingMode: 0,
            scriptPathId: pipelineScript.m_PathID,
            oldTypeHashHex: "1B65D134515F77361A13E2B20F6EA761");
        PopulateStripped2022PlayerSettings(ggm, pipelineFileId: 1, pipelinePathId: pipelineAsset.m_PathID);

        AddSceneCameraWithStrippedUrpData(
            scene,
            baseId: 100L,
            name: "MainCamera",
            scriptFileId: 1,
            scriptPathId: cameraDataScript.m_PathID,
            isOverlay: false,
            rendererIndex: -1,
            oldTypeHashHex: PlayerRenderPipelineSettings.Urp14CameraDataTypeHashA);
        AddSceneCameraWithStrippedUrpData(
            scene,
            baseId: 200L,
            name: "UiOverlayCamera",
            scriptFileId: 1,
            scriptPathId: cameraDataScript.m_PathID,
            isOverlay: true,
            rendererIndex: -1,
            oldTypeHashHex: PlayerRenderPipelineSettings.Urp14CameraDataTypeHashA);
        AddSceneCameraWithStrippedUrpData(
            scene,
            baseId: 300L,
            name: "UnrecognizedHashCamera",
            scriptFileId: 1,
            scriptPathId: cameraDataScript.m_PathID,
            isOverlay: false,
            rendererIndex: -1,
            oldTypeHashHex: "00112233445566778899AABBCCDDEEFF");

        var result = SceneCameraReader.Read([scene], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(result.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Universal, result.ActiveRenderPipeline);
        Assert.Equal(PlayerRenderPipelineSettings.UniversalRenderer, result.DefaultRenderer);
        Assert.NotNull(result.Volumes);
        Assert.Equal(3, result.Cameras.Length);
        Assert.False(result.Cameras[0].IsOverlay);
        Assert.True(result.Cameras[1].IsOverlay);
        Assert.False(result.Cameras[2].IsOverlay);
        Assert.All(result.Cameras, cam => Assert.Equal(PlayerRenderPipelineSettings.UniversalRenderer, cam.Renderer));
    }

    [Fact]
    public void SceneCameraReader_StillReportsErrorWhenUrpCameraHasNoPlayerPipelineSettings()
    {
        using var manager = new AssetsManager();
        var scene = CreateSyntheticSerializedFile(manager, "orphan-scene");
        scene.m_Types =
        [
            new SerializedType { classID = (int)ClassIDType.GameObject },
            new SerializedType { classID = (int)ClassIDType.Camera }
        ];
        var cameraDataScript = AddMonoScript(scene, 7164L, PlayerRenderPipelineSettings.UniversalNamespace, "UniversalAdditionalCameraData");
        AddSceneCameraWithStrippedUrpData(
            scene,
            baseId: 100L,
            name: "OrphanUrpCamera",
            scriptFileId: 0,
            scriptPathId: cameraDataScript.m_PathID,
            isOverlay: false,
            rendererIndex: -1,
            oldTypeHashHex: PlayerRenderPipelineSettings.Urp14CameraDataTypeHashA);

        var result = SceneCameraReader.Read([scene], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.NotNull(result.ShaderError);
        Assert.Contains("Cannot determine the active URP pipeline", result.ShaderError, StringComparison.Ordinal);
        Assert.Null(result.Volumes);
        Assert.Single(result.Cameras);
    }

    [Fact]
    public void ViewportFallback_OriginalShaderErrorDisablesDeferralAndWaitingForShaderFrame()
    {
        var snapshot = CreateMinimalSnapshot(originalShaderError: "Simulated pipeline metadata error.");
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        vm.LoadSnapshot(snapshot);

        Assert.True(vm.UseOriginalShaders);
        Assert.False(vm.IsShaderViewEnabled);
        Assert.False(MeshPreviewControl.ShouldWaitForSceneShaderFrame(vm, unifiedPresented: false));

        var control = new MeshPreviewControl();
        control.Arrange(new Rect(0, 0, 1280, 720));
        control.LoadFullScene3DStreaming(snapshot, vm);

        Assert.False(control.ShouldDeferOpenGlStreamingUploads());
        Assert.Equal((false, false), control.DeferScene3DInspectionAssets(snapshot, streamMeshes: true));

        var payload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv =
            [
                0f, 0f, 0f,  0f, 1f, 0f,  0f, 0f,
                1f, 0f, 0f,  0f, 1f, 0f,  1f, 0f,
                0f, 0f, 1f,  0f, 1f, 0f,  0f, 1f
            ],
            Indices = [0, 1, 2]
        };
        control.ApplyScene3DMeshBatch(snapshot, [(0, payload)]);
        control.ApplyScene3DTextureBatch(snapshot, [(0, new byte[4 * 4 * 4], 4, 4, false)]);

        var pendingMeshes = (ICollection)typeof(MeshPreviewControl)
            .GetField("pendingScene3DMeshUploads", PrivateInstance)!.GetValue(control)!;
        var pendingTextures = (ICollection)typeof(MeshPreviewControl)
            .GetField("pendingScene3DTextureUploads", PrivateInstance)!.GetValue(control)!;
        Assert.Single(pendingMeshes);
        Assert.Single(pendingTextures);
    }

    [Fact]
    public void ViewportFallback_SyncSettingsTriggersDeferredGlSyncWhenShaderViewBecomesDisabledWhileToggleRemainsOn()
    {
        var healthySnapshot = CreateMinimalSnapshot(originalShaderError: null);
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        vm.LoadSnapshot(healthySnapshot);

        Assert.True(vm.UseOriginalShaders);
        Assert.True(vm.IsShaderViewEnabled);
        Assert.True(MeshPreviewControl.ShouldWaitForSceneShaderFrame(vm, unifiedPresented: false));
        Assert.False(MeshPreviewControl.ShouldWaitForSceneShaderFrame(vm, unifiedPresented: true));

        var control = new MeshPreviewControl();
        control.Arrange(new Rect(0, 0, 1280, 720));
        control.LoadFullScene3DStreaming(healthySnapshot, vm);

        int syncRequests = 0;
        bool requestedMeshes = false;
        bool requestedTextures = false;
        control.Scene3DGlFallbackSyncRequested += (_, meshes, textures) =>
        {
            syncRequests++;
            requestedMeshes |= meshes;
            requestedTextures |= textures;
        };

        Assert.True(control.ShouldDeferOpenGlStreamingUploads());
        Assert.Equal((true, true), control.DeferScene3DInspectionAssets(healthySnapshot, streamMeshes: true));
        Assert.Equal(0, syncRequests);

        // Simulate loading a scene whose Environment reports an OriginalShaderError while UseOriginalShaders stays true.
        var erroredSnapshot = CreateMinimalSnapshot(originalShaderError: "Missing shader settings.");
        vm.LoadSnapshot(erroredSnapshot);
        Assert.True(vm.UseOriginalShaders);
        Assert.False(vm.IsShaderViewEnabled);
        Assert.False(control.ShouldDeferOpenGlStreamingUploads());
        Assert.False(MeshPreviewControl.ShouldWaitForSceneShaderFrame(vm, unifiedPresented: false));

        control.SyncScene3DSettingsFromViewModel();
        Assert.Equal(1, syncRequests);
        Assert.True(requestedMeshes);
        Assert.True(requestedTextures);
    }

    [Fact]
    public void ViewportFallback_TogglingOriginalShadersOnAndOffStillWorksWhenAvailable()
    {
        var snapshot = CreateMinimalSnapshot(originalShaderError: null);
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        vm.LoadSnapshot(snapshot);

        var control = new MeshPreviewControl();
        control.Arrange(new Rect(0, 0, 1280, 720));
        control.LoadFullScene3DStreaming(snapshot, vm);

        Assert.True(vm.IsShaderViewEnabled);
        Assert.True(control.ShouldDeferOpenGlStreamingUploads());
        Assert.True(MeshPreviewControl.ShouldWaitForSceneShaderFrame(vm, unifiedPresented: false));

        vm.UseOriginalShaders = false;
        Assert.False(vm.IsShaderViewEnabled);
        Assert.False(control.ShouldDeferOpenGlStreamingUploads());
        Assert.False(MeshPreviewControl.ShouldWaitForSceneShaderFrame(vm, unifiedPresented: false));

        vm.UseOriginalShaders = true;
        Assert.True(vm.IsShaderViewEnabled);
        Assert.True(control.ShouldDeferOpenGlStreamingUploads());
        Assert.True(MeshPreviewControl.ShouldWaitForSceneShaderFrame(vm, unifiedPresented: false));
    }

    private static Scene3DPreviewSnapshot CreateMinimalSnapshot(string? originalShaderError) =>
        new()
        {
            SceneTitle = "TestScene",
            BoundsMin = new NVector3(-5f, -5f, -5f),
            BoundsMax = new NVector3(5f, 5f, 5f),
            Environment = new Scene3DEnvironmentInfo
            {
                OriginalShaderError = originalShaderError,
                CameraVolumes = originalShaderError == null ? new Scene3DCameraVolumeStack(false, null, []) : null,
                ActiveRenderPipeline = originalShaderError == null ? PlayerRenderPipelineSettings.Universal : null
            },
            UniqueMeshes =
            [
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "TestMesh",
                    MeshSourceFileName = "scene0.assets",
                    MeshPathId = 1001L,
                    LocalMin = new NVector3(-1f, -1f, -1f),
                    LocalMax = new NVector3(1f, 1f, 1f)
                }
            ],
            UniqueTextures =
            [
                new Scene3DTextureRef(0, "scene0.assets#2001", PreserveAlpha: false)
            ],
            Items =
            [
                new Scene3DRenderItem
                {
                    Index = 0,
                    MeshIndex = 0,
                    TextureIndex = 0,
                    Name = "TestMeshItem",
                    SourceFileName = "scene0.assets",
                    GameObjectPathId = 3001L,
                    IsActive = true,
                    WorldMatrix = NMatrix.Identity,
                    WorldMin = new NVector3(-1f, -1f, -1f),
                    WorldMax = new NVector3(1f, 1f, 1f)
                }
            ]
        };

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
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.version = [2022, 3, 56, 1];
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static MonoScript AddMonoScript(SerializedFile file, long pathId, string ns, string className)
    {
        var script = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        script.assetsFile = file;
        script.m_PathID = pathId;
        script.type = ClassIDType.MonoScript;
        script.m_Name = className;
        script.m_Namespace = ns;
        script.m_ClassName = className;
        script.m_AssemblyName = "Unity.RenderPipelines.Universal.Runtime.dll";
        file.AddObject(script);
        return script;
    }

    private static MonoBehaviour AddSimpleStrippedMonoBehaviour(SerializedFile file, long pathId, long scriptPathId, string name)
    {
        var behaviour = (MonoBehaviour)RuntimeHelpers.GetUninitializedObject(typeof(MonoBehaviour));
        behaviour.assetsFile = file;
        behaviour.m_PathID = pathId;
        behaviour.type = ClassIDType.MonoBehaviour;
        behaviour.m_Enabled = 1;
        behaviour.m_GameObject = new PPtr<GameObject>(0, 0, file);
        behaviour.m_Script = new PPtr<MonoScript>(0, scriptPathId, file);
        behaviour.m_Name = name;
        behaviour.serializedType = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_Type = new TypeTree { m_Nodes = [] }
        };
        file.AddObject(behaviour);
        return behaviour;
    }

    private static MonoBehaviour CreateStrippedUrp14PipelineAsset(
        SerializedFile file,
        long pathId,
        string name,
        (int FileId, long PathId)[] renderers,
        int defaultRendererIndex,
        bool requireDepthTexture,
        bool requireOpaqueTexture,
        bool supportsHdr,
        int colorGradingMode,
        long scriptPathId = 7162L,
        string oldTypeHashHex = PlayerRenderPipelineSettings.Urp14PipelineAssetTypeHash,
        string scriptHashHex = PlayerRenderPipelineSettings.UniversalPipelineAssetScriptHash,
        int truncateBytes = 0)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // MonoBehaviour header: m_GameObject, m_Enabled (aligned), m_Script, m_Name (aligned)
        WritePPtr(w, 0, 0);
        w.Write((byte)1);
        AlignWriter(w);
        WritePPtr(w, 0, scriptPathId);
        WriteAlignedString(w, name);

        // URP 14 UniversalRenderPipelineAsset body
        w.Write(11); // k_AssetVersion
        w.Write(11); // k_AssetPreviousVersion
        w.Write(1);  // m_RendererType
        WritePPtr(w, 0, 0); // obsolete m_RendererData
        w.Write(renderers.Length);
        foreach (var (fid, pid) in renderers)
            WritePPtr(w, fid, pid);

        byte[] postList = new byte[284];
        BitConverter.TryWriteBytes(postList.AsSpan(0, 4), defaultRendererIndex);
        postList[4] = requireDepthTexture ? (byte)1 : (byte)0;
        postList[8] = requireOpaqueTexture ? (byte)1 : (byte)0;
        postList[20] = supportsHdr ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(postList.AsSpan(212, 4), colorGradingMode);
        BitConverter.TryWriteBytes(postList.AsSpan(216, 4), 32); // m_ColorGradingLutSize
        w.Write(postList);

        byte[] payload = ms.ToArray();
        if (truncateBytes > 0)
            payload = payload[..^truncateBytes];

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_OldTypeHash = Convert.FromHexString(oldTypeHashHex),
            m_ScriptID = Convert.FromHexString(scriptHashHex),
            m_Type = new TypeTree { m_Nodes = [] }
        };
        return RegisterRawMonoBehaviour(file, pathId, payload, st);
    }

    private static void AddSceneCameraWithStrippedUrpData(
        SerializedFile scene,
        long baseId,
        string name,
        int scriptFileId,
        long scriptPathId,
        bool isOverlay,
        int rendererIndex,
        string oldTypeHashHex)
    {
        long goId = baseId;
        long trId = baseId + 1;
        long camId = baseId + 2;
        long dataId = baseId + 3;

        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = scene;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 0;

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = scene;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, scene);
        tr.m_LocalPosition = new AssetStudio.Vector3(0f, 2f, -5f);
        tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        tr.m_Father = new PPtr<Transform>(0, 0, scene);
        tr.m_Children = [];

        var cam = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
        cam.assetsFile = scene;
        cam.m_PathID = camId;
        cam.type = ClassIDType.Camera;
        cam.m_GameObject = new PPtr<GameObject>(0, goId, scene);
        cam.m_Enabled = 1;
        cam.m_NearClipPlane = 0.3f;
        cam.m_FarClipPlane = 1000f;
        cam.m_FieldOfView = 60f;
        cam.m_CullingMask = uint.MaxValue;

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WritePPtr(w, 0, goId);
        w.Write((byte)1);
        AlignWriter(w);
        WritePPtr(w, scriptFileId, scriptPathId);
        WriteAlignedString(w, string.Empty);

        // URP 14 UniversalAdditionalCameraData body
        w.Write(1); // m_RenderShadows
        w.Write(2); // m_RequiresDepthTextureOption
        w.Write(2); // m_RequiresOpaqueTextureOption
        w.Write(isOverlay ? 1 : 0); // m_CameraType
        w.Write(0); // m_Cameras count
        byte[] postCameras = new byte[128];
        BitConverter.TryWriteBytes(postCameras.AsSpan(0, 4), rendererIndex); // m_RendererIndex
        BitConverter.TryWriteBytes(postCameras.AsSpan(4, 4), 1u); // m_VolumeLayerMask
        w.Write(postCameras);

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_OldTypeHash = Convert.FromHexString(oldTypeHashHex),
            m_ScriptID = Convert.FromHexString(PlayerRenderPipelineSettings.UniversalCameraDataScriptHash),
            m_Type = new TypeTree { m_Nodes = [] }
        };
        RegisterRawMonoBehaviour(scene, dataId, ms.ToArray(), st);

        go.m_Transform = tr;
        go.m_Components =
        [
            new PPtr<Component>(0, trId, scene),
            new PPtr<Component>(0, camId, scene),
            new PPtr<Component>(0, dataId, scene)
        ];
        scene.AddObject(go);
        scene.AddObject(tr);
        scene.AddObject(cam);
        var camInfo = new ObjectInfo { m_PathID = camId, classID = (int)ClassIDType.Camera };
        scene.m_Objects.Add(camInfo);
        scene.ObjectInfoDic[camId] = camInfo;
    }

    private static MonoBehaviour RegisterRawMonoBehaviour(
        SerializedFile file,
        long pathId,
        byte[] payload,
        SerializedType serializedType)
    {
        byte[] existing = [];
        if (file.reader?.BaseStream is MemoryStream prevMs)
            existing = prevMs.ToArray();

        long offset = existing.Length;
        byte[] combined = new byte[existing.Length + payload.Length];
        Buffer.BlockCopy(existing, 0, combined, 0, existing.Length);
        Buffer.BlockCopy(payload, 0, combined, existing.Length, payload.Length);
        file.reader = new FileReader(file.fileName, new MemoryStream(combined)) { Endian = EndianType.LittleEndian };

        var info = new ObjectInfo
        {
            m_PathID = pathId,
            classID = (int)ClassIDType.MonoBehaviour,
            byteStart = offset,
            byteSize = (uint)payload.Length,
            serializedType = serializedType
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;

        var objReader = new ObjectReader(file.reader, file, info);
        var behaviour = new MonoBehaviour(objReader);
        file.AddObject(behaviour);
        return behaviour;
    }

    private static void PopulateStripped2022PlayerSettings(SerializedFile ggm, int pipelineFileId, long pipelinePathId)
    {
        using var bytes = new MemoryStream();
        using var w = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);

        // Stripped Unity 2022 GraphicsSettings (hash 3B625F7E2F02835439539045922904A4)
        w.Write(new byte[7 * 16 + 4]); // built-in shaders and m_VideoShadersIncludeMode
        w.Write(0); // m_AlwaysIncludedShaders
        w.Write(0); // m_PreloadedShaders
        w.Write(0); // preloading time limit
        WritePPtr(w, 0, 0); // default sprite material
        WritePPtr(w, pipelineFileId, pipelinePathId); // m_CustomRenderPipeline

        ggm.reader = new FileReader(ggm.fileName, new MemoryStream(bytes.ToArray())) { Endian = EndianType.LittleEndian };
        var info = new ObjectInfo
        {
            m_PathID = 1L,
            classID = (int)ClassIDType.GraphicsSettings,
            byteStart = 0,
            byteSize = (uint)bytes.Length,
            serializedType = new SerializedType
            {
                classID = (int)ClassIDType.GraphicsSettings,
                m_OldTypeHash = Convert.FromHexString("3B625F7E2F02835439539045922904A4"),
                m_Type = new TypeTree { m_Nodes = [] }
            }
        };
        ggm.m_Objects.Add(info);
        ggm.ObjectInfoDic[1L] = info;
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        w.Write(utf8.Length);
        w.Write(utf8);
        AlignWriter(w);
    }

    private static void AlignWriter(BinaryWriter w)
    {
        int rem = (int)(w.BaseStream.Position % 4);
        if (rem != 0)
            w.Write(new byte[4 - rem]);
    }
}
