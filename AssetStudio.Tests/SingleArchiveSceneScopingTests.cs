#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Indexing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SingleArchiveSceneScopingTests
{
    [Fact]
    public void SingleArchive_SelectingLevel2_OnlyTargetsLevel2AndExcludesOtherLevelsAndLibraries()
    {
        using var manager = new AssetsManager();
        var globalManagers = CreateSyntheticSerializedFile(manager, "globalgamemanagers");
        var globalManagersAssets = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets");
        var builtinExtra = CreateSyntheticSerializedFile(manager, "unity_builtin_extra");
        var resources = CreateSyntheticSerializedFile(manager, "resources.assets");
        var sharedAssets0 = CreateSyntheticSerializedFile(manager, "sharedassets0.assets");
        var level0 = CreateSyntheticSerializedFile(manager, "level0");
        var level2 = CreateSyntheticSerializedFile(manager, "level2");

        long nextId = 100;
        AddRootGameObject(level0, ref nextId, "Level0_Root");
        AddRenderSettings(level0, ref nextId, ambientR: 0.9f, ambientG: 0.1f, ambientB: 0.1f, fogEnabled: true);

        AddRootGameObject(level2, ref nextId, "Level2_Root");
        AddRenderSettings(level2, ref nextId, ambientR: 0.2f, ambientG: 0.6f, ambientB: 0.8f, fogEnabled: false);

        AddRootGameObject(resources, ref nextId, "Resources_Prefab");
        AddRootGameObject(sharedAssets0, ref nextId, "SharedAssets0_Prefab");

        var scopeFiles = new List<SerializedFile>
        {
            globalManagers,
            globalManagersAssets,
            builtinExtra,
            resources,
            sharedAssets0,
            level0,
            level2
        };

        var targetFiles = Scene3DStreamingSceneAssembler.SelectTargetSceneFiles(scopeFiles, level2);

        Assert.Single(targetFiles);
        Assert.Same(level2, targetFiles[0]);

        var collectedRoots = new List<GameObject>();
        foreach (var sf in targetFiles)
        {
            collectedRoots.AddRange(SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true));
        }

        Assert.Single(collectedRoots);
        Assert.Equal("Level2_Root", collectedRoots[0].m_Name);

        Scene3DSceneBuilder.ExtractSceneEnvironmentAndLightmaps(
            targetFiles,
            static (_, _, _) => Scene3DAssetRef.Empty,
            new List<Scene3DLightInfo>(),
            out var environment,
            out _,
            static _ => null,
            manager.TypeTreeStore,
            CancellationToken.None);

        Assert.NotNull(environment);
        Assert.False(environment!.FogEnabled);
        Assert.InRange(environment.AmbientSkyColor.X, 0.19f, 0.21f);
        Assert.InRange(environment.AmbientSkyColor.Y, 0.59f, 0.61f);
        Assert.InRange(environment.AmbientSkyColor.Z, 0.79f, 0.81f);
    }

    [Fact]
    public void SingleArchive_EmptyLevel2_DoesNotPullInOtherLevelsOrLibraries()
    {
        using var manager = new AssetsManager();
        var level0 = CreateSyntheticSerializedFile(manager, "level0");
        var level2 = CreateSyntheticSerializedFile(manager, "level2");
        var resources = CreateSyntheticSerializedFile(manager, "resources.assets");
        var sharedAssets0 = CreateSyntheticSerializedFile(manager, "sharedassets0.assets");
        var globalManagers = CreateSyntheticSerializedFile(manager, "globalgamemanagers");
        var builtinExtra = CreateSyntheticSerializedFile(manager, "unity_builtin_extra");

        long nextId = 200;
        AddRootGameObject(level0, ref nextId, "Level0_Root");
        AddRenderSettings(level0, ref nextId, ambientR: 0.9f, ambientG: 0.1f, ambientB: 0.1f, fogEnabled: true);
        AddRootGameObject(resources, ref nextId, "Resources_Prefab");
        AddRootGameObject(sharedAssets0, ref nextId, "SharedAssets0_Prefab");

        var scopeFiles = new List<SerializedFile>
        {
            globalManagers,
            builtinExtra,
            resources,
            sharedAssets0,
            level0,
            level2
        };

        var targetFiles = Scene3DStreamingSceneAssembler.SelectTargetSceneFiles(scopeFiles, level2);

        Assert.Single(targetFiles);
        Assert.Same(level2, targetFiles[0]);
    }

    [Fact]
    public void SplitSceneBundle_MetadataOnlyPreferredFile_IncludesNonLibraryCompanion()
    {
        using var manager = new AssetsManager();
        var metaFile = CreateSyntheticSerializedFile(manager, "CAB-scene-meta");
        var companionFile = CreateSyntheticSerializedFile(manager, "CAB-scene-geometry");
        var sharedCompanion = CreateSyntheticSerializedFile(manager, "CAB-scene-meta.sharedAssets");
        var resources = CreateSyntheticSerializedFile(manager, "resources.assets");
        var otherLevel = CreateSyntheticSerializedFile(manager, "level0");

        long nextId = 300;
        AddRenderSettings(metaFile, ref nextId, ambientR: 0.3f, ambientG: 0.4f, ambientB: 0.5f, fogEnabled: false);
        AddRootGameObject(companionFile, ref nextId, "Companion_Root");
        AddRootGameObject(sharedCompanion, ref nextId, "Shared_Prefab");
        AddRootGameObject(resources, ref nextId, "Resources_Prefab");
        AddRootGameObject(otherLevel, ref nextId, "Level0_Root");

        var scopeFiles = new List<SerializedFile>
        {
            metaFile,
            companionFile,
            sharedCompanion,
            resources,
            otherLevel
        };

        var targetFiles = Scene3DStreamingSceneAssembler.SelectTargetSceneFiles(scopeFiles, metaFile);

        Assert.Equal(2, targetFiles.Count);
        Assert.Contains(metaFile, targetFiles);
        Assert.Contains(companionFile, targetFiles);
        Assert.DoesNotContain(sharedCompanion, targetFiles);
        Assert.DoesNotContain(resources, targetFiles);
        Assert.DoesNotContain(otherLevel, targetFiles);
    }

    [Fact]
    public void SplitSceneBundle_SharedAssetsPreferredFile_SwitchesToSceneSibling()
    {
        using var manager = new AssetsManager();
        var sharedCompanion = CreateSyntheticSerializedFile(manager, "BuildPlayer-Arena.sharedAssets");
        var mainScene = CreateSyntheticSerializedFile(manager, "BuildPlayer-Arena");

        long nextId = 400;
        AddRootGameObject(sharedCompanion, ref nextId, "Shared_Asset");
        AddRootGameObject(mainScene, ref nextId, "Arena_Root");
        AddRenderSettings(mainScene, ref nextId, ambientR: 0.5f, ambientG: 0.5f, ambientB: 0.5f, fogEnabled: false);

        var scopeFiles = new List<SerializedFile> { sharedCompanion, mainScene };

        var targetFiles = Scene3DStreamingSceneAssembler.SelectTargetSceneFiles(scopeFiles, sharedCompanion);

        Assert.Single(targetFiles);
        Assert.Same(mainScene, targetFiles[0]);
    }

    [Fact]
    public void Scene3DLayoutCacheFormatVersion_IsAtLeast22()
    {
        Assert.True(SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion >= 22);
    }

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
        sf.version = new[] { 2022, 3, 56, 1 };
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static GameObject AddRootGameObject(SerializedFile sf, ref long nextPathId, string name)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = nextPathId++;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 0;
        sf.AddObject(go);
        sf.m_Objects.Add(new ObjectInfo { m_PathID = go.m_PathID, classID = (int)ClassIDType.GameObject });

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = nextPathId++;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalPosition = new AssetStudio.Vector3(0f, 0f, 0f);
        tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        tr.m_Father = new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        sf.AddObject(tr);
        sf.m_Objects.Add(new ObjectInfo { m_PathID = tr.m_PathID, classID = (int)ClassIDType.Transform });

        go.m_Transform = tr;
        go.m_Components = new[] { new PPtr<Component>(0, tr.m_PathID, sf) };
        return go;
    }

    private static RenderSettings AddRenderSettings(
        SerializedFile sf,
        ref long nextPathId,
        float ambientR,
        float ambientG,
        float ambientB,
        bool fogEnabled)
    {
        var rs = (RenderSettings)RuntimeHelpers.GetUninitializedObject(typeof(RenderSettings));
        rs.assetsFile = sf;
        rs.m_PathID = nextPathId++;
        rs.type = ClassIDType.RenderSettings;
        rs.m_Fog = fogEnabled;
        rs.m_FogColor = new Color(0.5f, 0.5f, 0.5f, 1f);
        rs.m_FogMode = 1;
        rs.m_FogDensity = 0.01f;
        rs.m_LinearFogStart = 0f;
        rs.m_LinearFogEnd = 300f;
        rs.m_AmbientSkyColor = new Color(ambientR, ambientG, ambientB, 1f);
        rs.m_AmbientEquatorColor = new Color(ambientR, ambientG, ambientB, 1f);
        rs.m_AmbientGroundColor = new Color(ambientR, ambientG, ambientB, 1f);
        rs.m_AmbientIntensity = 1f;
        rs.m_AmbientMode = 3; // Flat / Color
        sf.AddObject(rs);
        sf.m_Objects.Add(new ObjectInfo { m_PathID = rs.m_PathID, classID = (int)ClassIDType.RenderSettings });
        return rs;
    }
}
