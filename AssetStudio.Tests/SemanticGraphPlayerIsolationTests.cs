using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SemanticGraphPlayerIsolationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoadedAndIndexedReferencesResolveOnlyTheOwningPlayer(bool loadTargets)
    {
        using var manager = new AssetsManager { LazyLoading = true };
        var other = FileFor(manager, "Extra", "resources.assets");
        var local = FileFor(manager, "Main", "resources.assets");
        var scene = FileFor(manager, "Main", "level0");
        var source = MaterialWithTexture(scene, "resources.assets");
        var otherTexture = Register<Texture2D>(other, 43, ClassIDType.Texture2D);
        var localTexture = Register<Texture2D>(local, 43, ClassIDType.Texture2D);
        foreach (var target in new[] { other, local })
        {
            manager.ProjectIndex.AddRecord(target.fileName, target.originalPath, 43, "Shared", ClassIDType.Texture2D);
            if (loadTargets)
                manager.assetsFileList.Add(target);
        }

        var expected = SemanticGraphService.GetSemanticAssetId(localTexture);
        var reference = source.m_SavedProperties.m_TexEnvs[0].Value.m_Texture;
        Assert.NotEqual(expected, SemanticGraphService.GetSemanticAssetId(otherTexture));
        Assert.Equal(expected, SemanticGraphService.FindSemanticHandleForPPtr(scene, 1, 43, ClassIDType.Texture)?.UniqueID);
        Assert.Equal(expected, SemanticGraphService.GetSemanticAssetIdFromPPtr(scene, reference, ClassIDType.Texture));
        Assert.Same(loadTargets ? localTexture : null, SemanticGraphService.ResolveTexturePPtrBackground(source, reference));

        var relations = new SemanticAssetRelations();
        SemanticGraphService.BuildSemanticRelationsForFilesBackground([scene], relations);
        Assert.Equal(expected, Assert.Single(relations.MaterialCaches).MainTextureAssetId);
        var edge = Assert.Single(relations.AssetEdges);
        Assert.True(edge.IsResolved);
        Assert.Equal(expected, edge.TargetAssetId);
    }

    [Fact]
    public void MissingLocalAssetDoesNotBorrowCompatibleObjectFromAnotherPlayer()
    {
        using var manager = new AssetsManager();
        var scene = FileFor(manager, "Main", "level0");
        MaterialWithTexture(scene, "resources.assets");
        var other = FileFor(manager, "Extra", "resources.assets");
        Register<Texture2D>(other, 43, ClassIDType.Texture2D);
        manager.assetsFileList.Add(other);
        manager.ProjectIndex.AddRecord(other.fileName, other.originalPath, 43, "Shared", ClassIDType.Texture2D);
        AssertUnresolved(scene);

        var local = FileFor(manager, "Main", "resources.assets");
        manager.assetsFileList.Add(local);
        AssertUnresolved(scene);
        manager.ProjectIndex.AddRecord(local.fileName, local.originalPath, 43, "NameCollision", ClassIDType.Mesh);
        AssertUnresolved(scene);
    }

    [Fact]
    public void ExplicitReferenceSelectsTheNamedSiblingPlayerEvenWhenLocalIdsMatch()
    {
        using var manager = new AssetsManager();
        var scene = FileFor(manager, "Main", "level0");
        var local = FileFor(manager, "Main", "resources.assets");
        var other = FileFor(manager, "Extra", "resources.assets");
        MaterialWithTexture(scene, Path.GetRelativePath(Path.GetDirectoryName(scene.originalPath)!, other.originalPath));
        foreach (var target in new[] { local, other })
        {
            Register<Texture2D>(target, 43, ClassIDType.Texture2D);
            manager.assetsFileList.Add(target);
            manager.ProjectIndex.AddRecord(target.fileName, target.originalPath, 43, "Shared", ClassIDType.Texture2D);
        }

        var expected = AssetHandle.BuildUniqueID(other, 43);
        Assert.Equal(expected, SemanticGraphService.FindSemanticHandleForPPtr(scene, 1, 43, ClassIDType.Texture)?.UniqueID);
        var edges = SemanticGraphService.BuildAssetReferenceIndexForFile(scene).SemanticRelations.AssetEdges;
        Assert.Equal(expected, Assert.Single(edges).TargetAssetId);
    }

    [Fact]
    public void DuplicateBundleEntryInOnePlayerIsAmbiguous()
    {
        using var manager = new AssetsManager();
        var scene = FileFor(manager, "Main", "level0");
        MaterialWithTexture(scene, "archive:/CAB-textures/CAB-textures");
        foreach (var bundle in new[] { "one.bundle", "two.bundle" })
        {
            var target = FileFor(manager, "Main", bundle);
            target.fileName = "CAB-textures";
            Register<Texture2D>(target, 43, ClassIDType.Texture2D);
            manager.assetsFileList.Add(target);
            manager.ProjectIndex.AddRecord(target.fileName, target.originalPath, 43, "Shared", ClassIDType.Texture2D);
        }
        AssertUnresolved(scene);
    }

    [Fact]
    public void AnimationSimilarityDoesNotCreateCrossPlayerReferences()
    {
        using var manager = new AssetsManager();
        var scene = FileFor(manager, "Main", "level0");
        var other = FileFor(manager, "Extra", "resources.assets");
        var local = FileFor(manager, "Main", "resources.assets");
        var clip = Register<AnimationClip>(scene, 16, ClassIDType.AnimationClip);
        clip.m_ClipBindingConstant = new AnimationClipBindingConstant
        {
            genericBindings = [new GenericBinding { typeID = ClassIDType.Transform, path = 11 }]
        };
        var mesh = Register<Mesh>(scene, 17, ClassIDType.Mesh);
        mesh.m_BoneNameHashes = [11];
        mesh.m_BindPose = [default];
        var foreignAvatar = RegisterAvatar(other);
        var localAvatar = RegisterAvatar(local);

        SemanticGraphService.BuildAnimationPreviewIndexesBackground([other, scene, local],
            out var clips, out var avatars, out var meshes, out _);
        Assert.Same(localAvatar, clips[clip]);
        Assert.Same(localAvatar, meshes[mesh]);
        Assert.Same(mesh, avatars[localAvatar]);
        Assert.Null(avatars[foreignAvatar]);
    }

    [Fact]
    public void PlainDataPlayersAndSynthesizedAnimationTargetsStayIsolated()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(temp.FullName, "Workspace");
            var firstData = Path.Combine(root, "Alpha", "Data");
            var secondData = Path.Combine(root, "Beta", "Data");
            Directory.CreateDirectory(firstData);
            Directory.CreateDirectory(secondData);
            var firstClipPath = Path.Combine(firstData, "level0");
            var secondAvatarPath = Path.Combine(secondData, "resources.assets");
            var firstAvatarPath = Path.Combine(firstData, "resources.assets");
            File.WriteAllBytes(firstClipPath, [1, 2, 3, 4]);
            File.WriteAllBytes(firstAvatarPath, [1, 2, 3, 4]);
            File.WriteAllBytes(secondAvatarPath, [1, 2, 3, 4]);

            var handles = new List<AssetHandle>
            {
                new()
                {
                    OriginalPath = firstClipPath,
                    SerializedFileName = "level0",
                    Type = ClassIDType.AnimationClip,
                    Name = "Walk",
                    PathID = 1,
                    ByteSize = 4,
                    UniqueID = AssetHandle.BuildUniqueID("level0", firstClipPath, 1)
                },
                new()
                {
                    OriginalPath = firstAvatarPath,
                    SerializedFileName = "resources.assets",
                    Type = ClassIDType.Avatar,
                    Name = "LocalAvatar",
                    PathID = 2,
                    ByteSize = 4,
                    UniqueID = AssetHandle.BuildUniqueID("resources.assets", firstAvatarPath, 2)
                },
                new()
                {
                    OriginalPath = secondAvatarPath,
                    SerializedFileName = "resources.assets",
                    Type = ClassIDType.Avatar,
                    Name = "ForeignAvatar",
                    PathID = 2,
                    ByteSize = 4,
                    UniqueID = AssetHandle.BuildUniqueID("resources.assets", secondAvatarPath, 2)
                }
            };

            using var cache = new SQLiteProjectIndexCache(Path.Combine(temp.FullName, "Cache"));
            var scan = ProjectScanner.ScanFolder(root);
            var sig = cache.GetFolderSignature(scan);
            Assert.Contains("_players1", sig, StringComparison.Ordinal);
            Assert.True(cache.SaveIndexCache(root, sig, scan, "2022.3.10f1", handles, markIndexingCompleted: true));

            using (var session = cache.BeginSemanticStagingSession(root, sig))
            {
                var batch = new SemanticAssetRelations();
                batch.AssetEdges.Add(new SemanticAssetEdgeRelation(
                    handles[0].UniqueID, "Avatar", "AnimatorAvatar", 0, handles[2].UniqueID, 1, 1, 1, 2, true));
                batch.RigBoneHashes.Add(new SemanticRigBoneHashEntry(handles[1].UniqueID, "", "", "", 456));
                batch.RigBoneHashes.Add(new SemanticRigBoneHashEntry(handles[2].UniqueID, "", "", "", 456));
                batch.ClipBoneHashes.Add(new SemanticClipBoneHashEntry(handles[0].UniqueID, 456, 1));
                session.FlushBatch(batch, clearBatch: true);
                Assert.True(session.Commit());
            }

            var targets = cache.LoadAnimationClipTargets(root, sig, handles[0].UniqueID);
            Assert.Single(targets);
            Assert.Equal(handles[1].UniqueID, targets[0].AvatarAssetId);
            Assert.DoesNotContain(targets, t => t.AvatarAssetId == handles[2].UniqueID);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void NonSuffixedPlayersWithGlobalGameManagersDoNotCrossMatchBones()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(temp.FullName, "Workspace");
            var firstDir = Path.Combine(root, "PlayerA");
            var secondDir = Path.Combine(root, "PlayerB");
            Directory.CreateDirectory(firstDir);
            Directory.CreateDirectory(secondDir);
            var firstGgm = Path.Combine(firstDir, "globalgamemanagers");
            var secondGgm = Path.Combine(secondDir, "globalgamemanagers");
            var firstClip = Path.Combine(firstDir, "clips.assets");
            var secondAvatar = Path.Combine(secondDir, "avatars.assets");
            foreach (var f in new[] { firstGgm, secondGgm, firstClip, secondAvatar })
                File.WriteAllBytes(f, [1, 2, 3, 4]);

            var handles = new List<AssetHandle>
            {
                new()
                {
                    OriginalPath = firstGgm,
                    SerializedFileName = "globalgamemanagers",
                    Type = ClassIDType.GameObject,
                    Name = "ggmA",
                    PathID = 1,
                    ByteSize = 4,
                    UniqueID = AssetHandle.BuildUniqueID("globalgamemanagers", firstGgm, 1)
                },
                new()
                {
                    OriginalPath = secondGgm,
                    SerializedFileName = "globalgamemanagers",
                    Type = ClassIDType.GameObject,
                    Name = "ggmB",
                    PathID = 1,
                    ByteSize = 4,
                    UniqueID = AssetHandle.BuildUniqueID("globalgamemanagers", secondGgm, 1)
                },
                new()
                {
                    OriginalPath = firstClip,
                    SerializedFileName = "clips.assets",
                    Type = ClassIDType.AnimationClip,
                    Name = "ClipA",
                    PathID = 2,
                    ByteSize = 4,
                    UniqueID = AssetHandle.BuildUniqueID("clips.assets", firstClip, 2)
                },
                new()
                {
                    OriginalPath = secondAvatar,
                    SerializedFileName = "avatars.assets",
                    Type = ClassIDType.Avatar,
                    Name = "AvatarB",
                    PathID = 3,
                    ByteSize = 4,
                    UniqueID = AssetHandle.BuildUniqueID("avatars.assets", secondAvatar, 3)
                }
            };

            using var cache = new SQLiteProjectIndexCache(Path.Combine(temp.FullName, "Cache"));
            var scan = ProjectScanner.ScanFolder(root);
            var sig = cache.GetFolderSignature(scan);
            Assert.Contains("_players1", sig, StringComparison.Ordinal);
            Assert.True(cache.SaveIndexCache(root, sig, scan, "2022.3.10f1", handles, markIndexingCompleted: true));

            using (var session = cache.BeginSemanticStagingSession(root, sig))
            {
                var batch = new SemanticAssetRelations();
                batch.RigBoneHashes.Add(new SemanticRigBoneHashEntry(handles[3].UniqueID, "", "", "", 789));
                batch.ClipBoneHashes.Add(new SemanticClipBoneHashEntry(handles[2].UniqueID, 789, 1));
                session.FlushBatch(batch, clearBatch: true);
                Assert.True(session.Commit());
            }

            Assert.Empty(cache.LoadAnimationClipTargets(root, sig, handles[2].UniqueID));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static Avatar RegisterAvatar(SerializedFile file)
    {
        var avatar = Register<Avatar>(file, 4, ClassIDType.Avatar);
        avatar.m_Avatar = (AvatarConstant)RuntimeHelpers.GetUninitializedObject(typeof(AvatarConstant));
        avatar.m_Avatar.m_AvatarSkeleton = (Skeleton)RuntimeHelpers.GetUninitializedObject(typeof(Skeleton));
        avatar.m_Avatar.m_AvatarSkeleton.m_ID = [11];
        avatar.m_TOS = [new KeyValuePair<uint, string>(11, "Arm")];
        return avatar;
    }

    private static void AssertUnresolved(SerializedFile scene)
    {
        Assert.Null(SemanticGraphService.FindSemanticHandleForPPtr(scene, 1, 43, ClassIDType.Texture));
        var relations = SemanticGraphService.BuildAssetReferenceIndexForFile(scene).SemanticRelations;
        var edge = Assert.Single(relations.AssetEdges);
        Assert.False(edge.IsResolved);
        Assert.Empty(edge.TargetAssetId);
        Assert.Empty(Assert.Single(relations.MaterialCaches).MainTextureAssetId);
    }

    private static SerializedFile FileFor(AssetsManager manager, string player, string fileName)
    {
        var file = AnimatorGraphAndClipMetaTests.CreateSyntheticSerializedFile(fileName, "2022.3.0f1");
        file.assetsManager = manager;
        file.originalPath = file.fullName = Path.Combine(Path.GetTempPath(), player, "App_Data", fileName);
        return file;
    }

    private static T Register<T>(SerializedFile file, long id, ClassIDType type) where T : NamedObject
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = file;
        obj.m_PathID = id;
        obj.type = type;
        obj.m_Name = type.ToString();
        file.AddObject(obj);
        file.ObjectInfoDic[id] = new ObjectInfo { m_PathID = id, classID = (int)type };
        return obj;
    }

    private static Material MaterialWithTexture(SerializedFile scene, string reference)
    {
        scene.m_Externals.Add(new FileIdentifier { fileName = Path.GetFileName(reference), pathName = reference });
        var source = Register<Material>(scene, 1, ClassIDType.Material);
        var texture = new UnityTexEnv(new PPtr<Texture>(1, 43, scene), new Vector2(1, 1), new Vector2(0, 0));
        source.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = [new KeyValuePair<string, UnityTexEnv>("_MainTex", texture)],
            m_Colors = []
        };
        return source;
    }
}
